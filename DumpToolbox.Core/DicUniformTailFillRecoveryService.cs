using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Hash-verifies a uniform payload fill in an unallocated, canonical blank CD tail.</summary>
public sealed class DicUniformTailFillRecoveryService
{
    private const int MaximumTailSectors = 155;

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.SectorCount < 19 || inspection.SectorCount > long.MaxValue / 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        long length = inspection.SectorCount * 2352, end = checked(inspection.BaseLba + inspection.SectorCount);
        if (new FileInfo(imagePath).Length != length) return null;
        long lastUsed = inspection.BaseLba + 19;
        foreach (var entry in inspection.Entries.Where(e => e.DataLength > 0))
        {
            if (entry.Extents is { Count: > 0 })
                foreach (var extent in entry.Extents)
                    lastUsed = Math.Max(lastUsed, checked(extent.ExtentLba + Math.Max(extent.PhysicalSectorCount, (extent.DataLength + 2047) / 2048)));
            else lastUsed = Math.Max(lastUsed, checked(entry.ExtentLba + Math.Max(entry.PhysicalSectorCount, (entry.DataLength + 2047) / 2048)));
        }
        if (lastUsed >= end) return null;
        var protectedMetadata = DicLogImportService.ReadFilesystemProtection(inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null }, cancellationToken);
        var capturedErrors = (inspection.CompanionPaths ?? [])
            .Where(path => path.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            .SelectMany(path => DicRawErrorRecoveryService.ReadCaptures(path, cancellationToken).Keys).ToHashSet();
        var frames = new List<(long Lba, byte[] Before, uint Crc, Crc32.ShiftOperator Shift)>();
        using (var input = File.OpenRead(imagePath))
            for (long lba = end - 1; lba >= Math.Max(lastUsed, end - MaximumTailSectors); lba--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (protectedMetadata.Contains(lba) || capturedErrors.Contains(lba) || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                    inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true || inspection.DicBlockIndicatorLbas.Contains(lba) ||
                    inspection.DicMode1ReservedOverrides.ContainsKey(lba) || inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true ||
                    inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true || inspection.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true) break;
                var before = new byte[2352]; input.Position = (lba - inspection.BaseLba) * 2352; input.ReadExactly(before);
                int user = before[15] == 1 ? 16 : before[15] == 2 && (before[18] & 32) == 0 ? 24 : -1;
                var header = new byte[2352];
                if (user >= 0) CdRawSectorCodec.InitializeSector(header, lba, before[15]);
                if (user < 0 || before.AsSpan(user, 2048).ContainsAnyExcept((byte)0) ||
                    !before.AsSpan(0, 16).SequenceEqual(header.AsSpan(0, 16)) ||
                    user == 16 && before.AsSpan(2068, 8).ContainsAnyExcept((byte)0) ||
                    user == 24 && !before.AsSpan(16, 4).SequenceEqual(before.AsSpan(20, 4)) ||
                    !Fill(before, 0).AsSpan().SequenceEqual(before)) break;
                frames.Add((lba, before, Crc32.Compute(before), Crc32.CreateShiftOperator((end - lba - 1) * 2352)));
            }
        if (frames.Count == 0) return null;
        baselineHashes ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: cancellationToken);
        uint baseline = uint.Parse(baselineHashes.Hashes["CRC32"], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        string candidate = imagePath + $".{Guid.NewGuid():N}.uniform-tail-candidate";
        progress?.Report($"UNIFORM TAIL: Testing all nonzero payload byte values across 1–{frames.Count} unallocated blank Mode 1 / Mode 2 Form 1 tail sector(s); every supplied target hash must match.");
        try
        {
            for (int fill = 1; fill <= 255; fill++)
            {
                uint crc = baseline; var patches = new List<ImageBytePatch>();
                foreach (var frame in frames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var after = Fill(frame.Before, (byte)fill);
                    crc ^= frame.Shift.Apply(frame.Crc ^ Crc32.Compute(after));
                    patches.Add(new((frame.Lba - inspection.BaseLba) * 2352, frame.Before, after));
                    if (crc != expected) continue;
                    await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                        new(new(true, 0, 0, 0, "uniform unallocated tail fill", []), patches), cancellationToken: cancellationToken);
                    var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                    bool Matches(string key, string? value) => string.IsNullOrWhiteSpace(value) || hashes.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
                    if (hashes.FileLength != length || !Matches("CRC32", inspection.ExpectedImageCrc32) ||
                        !Matches("MD5", inspection.ExpectedImageMd5) || !Matches("SHA-1", inspection.ExpectedImageSha1)) continue;
                    File.Move(candidate, imagePath, true);
                    progress?.Report($"UNIFORM TAIL MATCHED: payload byte {fill:X2} in {patches.Count} unallocated tail sector(s), with regenerated EDC/ECC; size and every supplied target hash match.");
                    return hashes with { FilePath = imagePath };
                }
            }
            progress?.Report("UNIFORM TAIL: No complete target match; output was left unchanged.");
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    private static byte[] Fill(byte[] before, byte value)
    {
        var frame = (byte[])before.Clone(); bool mode1 = frame[15] == 1;
        frame.AsSpan(mode1 ? 16 : 24, 2048).Fill(value);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(mode1 ? 2064 : 2072),
            CdRawSectorCodec.ComputeEdc(frame.AsSpan(mode1 ? 0 : 16, mode1 ? 2064 : 2056)));
        CdRawSectorCodec.GenerateEcc(frame, !mode1);
        return frame;
    }
}
