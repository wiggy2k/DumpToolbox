using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Bounded hash-only recovery for one unlogged ISO path-table padding byte.</summary>
public sealed class DicPathTablePaddingRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.ImageKind != SkeletonImageKind.Raw2352 || inspection.SectorCount is <= 0 or > 450_000 || inspection.BaseLba < 0 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) ||
            new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) ||
            !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;

        var cells = ReadCells(inspection, imagePath, cancellationToken);
        if (cells.Count == 0) return null;
        var screen = new ImageCrc32Patches(baseline.FileLength, initial);
        foreach (var cell in cells)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int value = 1; value < 256; value++)
            {
                var next = cell.Frame.ToArray();
                int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(next);
                next[user + cell.PayloadOffset] = (byte)value;
                long nativeLba = cell.RelativeLba + inspection.BaseLba;
                SkeletonResurrectionService.RebuildForm1ProtectionFields(next,
                    inspection.DicMode2Form1QFaultLbas?.Contains(nativeLba) == true);
                SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, nativeLba, next);
                var patch = new ImageBytePatch(cell.RelativeLba * 2352, cell.Frame, next);
                if (screen.Calculate([patch]) != wanted) continue;
                var hashes = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline,
                    new(true, 0, 0, 0, "One unlogged path-table identifier padding byte", []), [patch], cancellationToken);
                if (hashes is null) continue;
                progress?.Report("DIC PATH-TABLE PADDING: One unlogged identifier padding byte matches the size and every supplied target hash.");
                return hashes;
            }
        }
        return null;
    }

    private sealed record Cell(long RelativeLba, int PayloadOffset, byte[] Frame);

    private static IReadOnlyList<Cell> ReadCells(SkeletonInspectionResult inspection, string path, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        var positions = new HashSet<(long Lba, int Offset)>();
        var tables = new HashSet<(long Lba, int Bytes)>();
        bool primary = false, terminated = false;
        byte[]? Read(long relative)
        {
            if (relative < 0 || relative >= inspection.SectorCount) return null;
            var frame = new byte[2352]; stream.Position = relative * 2352; stream.ReadExactly(frame);
            return DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame) < 0 ? null : frame;
        }
        for (int vd = 16; vd < Math.Min(48, inspection.SectorCount); vd++)
        {
            token.ThrowIfCancellationRequested();
            var frame = Read(vd); if (frame is null) return [];
            int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
            var p = frame.AsSpan(user, 2048);
            if (!p.Slice(1, 5).SequenceEqual("CD001"u8) || p[6] != 1) return [];
            if (p[0] == 255) { terminated = true; break; }
            if (p[0] is not (1 or 2)) continue;
            primary |= p[0] == 1;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(132, 4));
            if (length is 0 or > 65536 || BinaryPrimitives.ReadUInt32BigEndian(p.Slice(136, 4)) != length) return [];
            foreach (int field in new[] { 140, 144, 148, 152 })
            {
                uint absolute = field < 148 ? BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(field, 4)) :
                    BinaryPrimitives.ReadUInt32BigEndian(p.Slice(field, 4));
                if (absolute == 0) continue;
                long relative = absolute - inspection.BaseLba;
                if (relative < 0 || relative + (length + 2047L) / 2048 > inspection.SectorCount) return [];
                if (!tables.Add((relative, (int)length))) continue;
                var table = new byte[length];
                for (int n = 0; n < table.Length; n += 2048)
                {
                    var page = Read(relative + n / 2048); if (page is null) return [];
                    int at = DicJolietPathTableOrderingRecoveryService.PayloadOffset(page);
                    page.AsSpan(at, Math.Min(2048, table.Length - n)).CopyTo(table.AsSpan(n));
                }
                for (int n = 0; n < table.Length;)
                {
                    if (n + 8 > table.Length) return [];
                    int name = table[n], record = 8 + name + (name & 1);
                    if (name == 0 || n + record > table.Length) return [];
                    if ((name & 1) != 0 && table[n + 8 + name] == 0)
                        positions.Add((relative + (n + 8 + name) / 2048, (n + 8 + name) % 2048));
                    n += record;
                }
            }
        }
        if (!primary || !terminated || positions.Count is 0 or > 64) return [];
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        var result = new List<Cell>();
        foreach (var (relative, offset) in positions.OrderBy(p => p.Lba).ThenBy(p => p.Offset))
        {
            long lba = relative + inspection.BaseLba;
            if (inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                known.TryGetValue(lba, out var capture) && capture.Known[offset] ||
                inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 }
                    ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047L) / 2048)
                    : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047L) / 2048))) continue;
            var frame = Read(relative); if (frame is not null) result.Add(new(relative, offset, frame));
        }
        return result;
    }
}
