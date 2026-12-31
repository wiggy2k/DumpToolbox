using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests the one-byte or UCS-2 zero root identifier without changing table geometry.</summary>
public sealed class DicJolietRootPathTableRecoveryService
{
    private SkeletonInspectionResult? _inspection;
    private string? _path;
    private IReadOnlyDictionary<long, (byte[] Data, bool[] Known)>? _known;
    private IReadOnlySet<long>? _primary;
    private readonly DicUniformJolietXaRecoveryService _uniformXa = new();

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, IReadOnlyList<ImageBytePatch>? metadataPatches = null,
        ImageCrc32Patches? crcScreen = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        var patches = (metadataPatches ?? []).ToDictionary(patch => patch.Offset);
        if (patches.Values.Any(patch => patch.Offset % inspection.SectorSize != 0 ||
            patch.Original.Length != inspection.SectorSize || patch.Replacement.Length != inspection.SectorSize)) return null;
        using var stream = File.OpenRead(imagePath);
        byte[]? Read(long lba)
        {
            long index = lba - inspection.BaseLba;
            if (index < 0 || index >= inspection.SectorCount || (index + 1) * inspection.SectorSize > stream.Length) return null;
            var frame = new byte[inspection.SectorSize]; stream.Position = index * inspection.SectorSize; stream.ReadExactly(frame);
            if (!patches.TryGetValue(index * inspection.SectorSize, out var patch)) return frame;
            return frame.AsSpan().SequenceEqual(patch.Original) ? patch.Replacement : null;
        }
        byte[]? svd = null; int user = -1;
        for (long lba = Math.Max(16, inspection.BaseLba); lba < Math.Min(64 + inspection.BaseLba, inspection.BaseLba + inspection.SectorCount); lba++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = Read(lba); if (frame is null) return null; int offset = User(frame);
            if (offset >= 0 && frame[offset] == 2 && frame.AsSpan(offset + 1, 5).SequenceEqual("CD001"u8))
            { svd = frame; user = offset; break; }
        }
        if (svd is null) return null;
        uint root = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(user + 158));
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(user + 132));
        if (root != BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(user + 162)) || size < 10 ||
            size != BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(user + 136))) return null;
        if (!ReferenceEquals(_inspection, inspection) || _path != imagePath)
        {
            _known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
            _primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = imagePath }, cancellationToken);
            _inspection = inspection; _path = imagePath;
        }
        byte? initial = null; int changed = 0;
        var visitedTables = new HashSet<(uint Lba, bool LittleEndian)>();
        foreach (var table in new[] { (140, true), (144, true), (148, false), (152, false) })
        {
            uint lba = table.Item2 ? BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(user + table.Item1))
                : BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(user + table.Item1));
            if (lba == 0) continue;
            if (!visitedTables.Add((lba, table.Item2))) continue;
            if (_primary!.Contains(lba) || inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                inspection.Entries.Any(entry => entry.SpecialKind == SkeletonSpecialKind.None && entry.DataLength > 0 &&
                    (entry.Extents is { Count: > 0 } ? entry.Extents.Any(extent => lba >= extent.ExtentLba &&
                        lba - extent.ExtentLba < (extent.DataLength + 2047) / 2048) : lba >= entry.ExtentLba &&
                        lba - entry.ExtentLba < (entry.DataLength + 2047) / 2048))) return null;
            var before = Read(lba); if (before is null) return null; int offset = User(before); if (offset < 0) return null;
            byte identifierLength = before[offset];
            if (identifierLength is not (1 or 2) || before[offset + 1] != 0 || before[offset + 8] != 0 || before[offset + 9] != 0 ||
                (initial is byte value && value != identifierLength)) return null;
            uint extent = table.Item2 ? BinaryPrimitives.ReadUInt32LittleEndian(before.AsSpan(offset + 2))
                : BinaryPrimitives.ReadUInt32BigEndian(before.AsSpan(offset + 2));
            ushort parent = table.Item2 ? BinaryPrimitives.ReadUInt16LittleEndian(before.AsSpan(offset + 6))
                : BinaryPrimitives.ReadUInt16BigEndian(before.AsSpan(offset + 6));
            if (extent != root || parent != 1) return null;
            initial = identifierLength; byte replacementLength = identifierLength == 1 ? (byte)2 : (byte)1;
            if (_known!.TryGetValue(lba, out var evidence) && evidence.Known[0] && evidence.Data[0] != replacementLength) return null;
            var after = (byte[])before.Clone(); after[offset] = replacementLength;
            if (inspection.SectorSize == 2352)
            {
                SkeletonResurrectionService.RebuildForm1ProtectionFields(after, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, lba, after);
            }
            long position = (lba - inspection.BaseLba) * inspection.SectorSize;
            patches[position] = new(position, patches.TryGetValue(position, out var previous) ? previous.Original : before, after);
            changed++;
        }
        if (changed == 0) return null;
        var candidatePatches = patches.Values.OrderBy(patch => patch.Offset).ToArray();
        if (crcScreen is null)
        {
            if (baselineHashes?.Hashes.ContainsKey("CRC32") != true)
                baselineHashes = await new HashCalculationService().CalculateAsync(imagePath,
                    new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            crcScreen = new(stream.Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        }
        stream.Dispose();
        if (crcScreen.Calculate(candidatePatches) != expected)
            return await _uniformXa.TryRecoverAsync(inspection, imagePath, baselineHashes, progress, cancellationToken, candidatePatches, crcScreen);
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".root-path-table-candidate";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "supplementary path-table root identifier", []), candidatePatches), cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            if (!Matches("CRC32", inspection.ExpectedImageCrc32) || !Matches("MD5", inspection.ExpectedImageMd5) || !Matches("SHA-1", inspection.ExpectedImageSha1)) return null;
            File.Move(candidate, imagePath, true);
            progress?.Report($"JOLIET: Verified {3 - initial} byte root identifier in {changed} path-table copy/copies; every original hash matches.");
            return hashes;
            bool Matches(string kind, string? hash) => string.IsNullOrWhiteSpace(hash) || hashes.Hashes[kind].Equals(hash, StringComparison.OrdinalIgnoreCase);
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    private static int User(byte[] frame) => frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 :
        frame[15] == 2 && (frame[18] & 0x20) == 0 ? 24 : -1;
}
