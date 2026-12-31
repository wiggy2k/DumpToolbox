using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

public sealed record DicRootXaRecoveryResult(byte FileNumber, HashCalculationResult Hashes);

/// <summary>Verifies the supplementary root's otherwise unproven XA object number.</summary>
public sealed class DicRootXaRecoveryService
{
    public Task<DicRootXaRecoveryResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
        => TryRecoverCoreAsync(inspection, imagePath, baselineHashes, progress, cancellationToken, true);

    internal Task<DicRootXaRecoveryResult?> TryRecoverBeforeEofAsync(SkeletonInspectionResult inspection,
        string imagePath, HashCalculationResult? baselineHashes, IProgress<string>? progress,
        CancellationToken cancellationToken)
        => TryRecoverCoreAsync(inspection, imagePath, baselineHashes, progress, cancellationToken, false);

    private async Task<DicRootXaRecoveryResult?> TryRecoverCoreAsync(SkeletonInspectionResult inspection,
        string imagePath, HashCalculationResult? baselineHashes, IProgress<string>? progress,
        CancellationToken cancellationToken, bool combineLoggedRawModes)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        if (new FileInfo(imagePath).Length != checked(inspection.SectorCount * inspection.SectorSize)) return null;
        long rootLba = -1; byte[]? root = null;
        using (var stream = File.OpenRead(imagePath))
        {
            for (int index = 16; index < Math.Min(64, inspection.SectorCount); index++)
            {
                stream.Position = (long)index * inspection.SectorSize;
                var frame = new byte[inspection.SectorSize]; stream.ReadExactly(frame);
                int offset = UserOffset(frame);
                if (offset < 0 || frame[offset] != 2 || !frame.AsSpan(offset + 1, 5).SequenceEqual("CD001"u8)) continue;
                rootLba = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(offset + 158)); break;
            }
            long relative = rootLba - inspection.BaseLba;
            if (relative < 0 || relative >= inspection.SectorCount ||
                inspection.DicExactRawSectorOverrides?.ContainsKey(rootLba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(rootLba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(rootLba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(rootLba) == true) return null;
            stream.Position = relative * inspection.SectorSize;
            root = new byte[inspection.SectorSize]; stream.ReadExactly(root);
        }
        int userOffset = UserOffset(root); if (userOffset < 0) return null;
        int position = 0; var fields = new List<int>();
        for (int index = 0; index < 2; index++)
        {
            int record = userOffset + position, length = root[record];
            if (length < 48 || position + length > 2048 || root[record + 32] != 1 || root[record + 33] != index || (root[record + 25] & 2) == 0) return null;
            int tail = record + 34;
            if (root[tail + 6] != 'X' || root[tail + 7] != 'A') return null;
            fields.Add(tail + 8); position += length;
        }
        if (root[fields[0]] != root[fields[1]]) return null;
        if (DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = imagePath }, cancellationToken).Contains(rootLba) ||
            inspection.Entries.Any(entry => !entry.IsSpecial && entry.DataLength > 0 &&
                (entry.Extents is { Count: > 0 }
                    ? entry.Extents.Any(extent => rootLba >= extent.ExtentLba && rootLba - extent.ExtentLba < (extent.DataLength + 2047) / 2048)
                    : rootLba >= entry.ExtentLba && rootLba - entry.ExtentLba < (entry.DataLength + 2047) / 2048))) return null;
        var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        bool Allowed(byte number) => !known.TryGetValue(rootLba, out var evidence) || fields.All(field =>
            !evidence.Known[field - userOffset] || evidence.Data[field - userOffset] == number);
        if (baselineHashes?.Hashes.ContainsKey("CRC32") != true) baselineHashes = await new HashCalculationService().CalculateAsync(imagePath,
            new HashCalculationOptions(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
        var crc = new ImageCrc32Patches(new FileInfo(imagePath).Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".root-xa-candidate";
        var rawCombinations = new List<IReadOnlyList<ImageBytePatch>>();
        var prepared = new Dictionary<byte, ImageBytePatch[]>();
        ImageBytePatch[] Build(byte number)
        {
            if (prepared.TryGetValue(number, out var cached)) return cached;
            byte[] replacement = (byte[])root.Clone(); foreach (int field in fields) replacement[field] = number;
            if (inspection.SectorSize == 2352)
            {
                SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(rootLba) == true);
                SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, rootLba, replacement);
            }
            return prepared[number] = [new((rootLba - inspection.BaseLba) * inspection.SectorSize, root, replacement)];
        }
        uint zeroCrc = crc.Calculate(Build(0));
        uint[] basis = Enumerable.Range(0, 8).Select(bit => crc.Calculate(Build((byte)(1 << bit))) ^ zeroCrc).ToArray();
        try
        {
            for (int number = 0; number < 256; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (number == root[fields[0]] || !Allowed((byte)number)) continue;
                if (combineLoggedRawModes && inspection.SectorSize == 2352 && inspection.DicBlockIndicatorLbas.Count > 0)
                    rawCombinations.Add(Build((byte)number));
                uint candidateCrc = zeroCrc;
                for (int bit = 0; bit < 8; bit++) if ((number & (1 << bit)) != 0) candidateCrc ^= basis[bit];
                if (candidateCrc != expected)
                {
                    continue;
                }
                ImageBytePatch[] patches = Build((byte)number);
                if (crc.Calculate(patches) != expected) continue;
                progress?.Report($"JOLIET XA: root object number {number:X2} matches CRC32; verifying all original hashes.");
                await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                    new(new(true, 0, 0, 0, "root XA number", []), patches), cancellationToken: cancellationToken);
                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                if (!Matches("CRC32", inspection.ExpectedImageCrc32) || !Matches("MD5", inspection.ExpectedImageMd5) || !Matches("SHA-1", inspection.ExpectedImageSha1)) continue;
                File.Move(candidate, imagePath, true); return new((byte)number, hashes);
                bool Matches(string algorithm, string? expectedHash) => string.IsNullOrWhiteSpace(expectedHash) || hashes.Hashes[algorithm].Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
            }
            // Parse raw logs and enumerate their Mode-byte options once, then
            // screen the bounded root-number product without rewriting images.
            if (rawCombinations.Count > 0)
            {
                var combined = await new DicRawErrorRecoveryService().TryRecoverAsync(inspection,
                    imagePath, baselineHashes, progress, cancellationToken, metadataCandidates: rawCombinations);
                if (combined is not null)
                {
                    using var verified = File.OpenRead(imagePath);
                    verified.Position = (rootLba - inspection.BaseLba) * inspection.SectorSize + fields[0];
                    return new((byte)verified.ReadByte(), combined);
                }
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
    private static int UserOffset(byte[] frame) => frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 0x20) == 0 ? 24 : -1;
}
