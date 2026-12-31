using System.Buffers.Binary;
using System.Globalization;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One native child-record path-table numbering candidate; preserves directory records and extents.</summary>
public sealed partial class DicPrimaryChildPathTableRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!current.Updated || inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize != 2352 || baseline.FileLength != inspection.SectorCount * 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            current.RecordOrdering is null ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path)) ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is not null) return null;
        var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
        var importer = new DicLogImportService();
        var patches = BuildTableCandidate(active, imagePath, cancellationToken);
        if (patches is null || patches.Count == 0) return null;
        progress?.Report($"JOLIET CHILD TABLES: Testing native child-record numbering in {patches.Count:N0} supplementary table sector(s), retaining all generated names and directory records.");
        var preview = new DicJolietMetadataPreview(current, patches);
        var primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, cancellationToken);
        var allowed = ReadDeclaredTableCells(active, imagePath, cancellationToken);
        if (allowed is null) return null;
        var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        if (preview.Patches.Any(p => !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(
                inspection, p, allowed, primary, known))) return null;
        // Every replacement must be in a declared supplementary path-table copy;
        // generated directory records, source names and extents remain untouched.
        var screen = new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        if (screen.Calculate(preview.Patches) != expected) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".native-child-tables";
        try
        {
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            if (actual.FileLength != baseline.FileLength || !DicTargetVerification.MatchesHashes(inspection, actual)) return null;
            File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET CHILD TABLES: Logged primary child-directory order numbers supplementary path tables; existing records and extents are preserved; size and every supplied target hash match.");
            return actual with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    private static HashSet<long>? ReadDeclaredTableCells(SkeletonInspectionResult inspection, string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        var cells = new HashSet<long>(); int supplementary = 0;
        for (long lba = 16; lba < 64; lba++)
        {
            token.ThrowIfCancellationRequested();
            if ((lba + 1) * 2352 > input.Length) return null;
            var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
            int user = frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
            if (user < 0 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) return null;
            if (frame[user] == 255) break;
            if (frame[user] != 2) continue;
            supplementary++;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 132));
            if (length is 0 or > 1048576 || length != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + 136))) return null;
            foreach (int at in new[] { 140, 144, 148, 152 })
            {
                uint start = at < 148 ? BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + at)) : BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + at));
                if (start == 0) continue;
                long count = (length + 2047L) / 2048;
                if (start + count > inspection.SectorCount) return null;
                for (long n = 0; n < count; n++) cells.Add(start + n);
            }
        }
        return supplementary == 1 && cells.Count > 0 ? cells : null;
    }

    private static bool Visit(string path, Action<long, byte[]> record, CancellationToken token, bool supplementary)
    {
        using var input = File.OpenRead(path);
        byte[]? Read(long lba)
        {
            token.ThrowIfCancellationRequested();
            if (lba < 0 || lba * 2352 + 2352 > input.Length) return null;
            var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
            int user = frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
            return user < 0 ? null : frame.AsSpan(user, 2048).ToArray();
        }
        var queue = new Queue<(uint Lba, uint Length)>();
        for (long l = 16; l < 64; l++)
        {
            var page = Read(l); if (page is null || !page.AsSpan(1, 5).SequenceEqual("CD001"u8)) break;
            if (page[0] == (supplementary ? 2 : 1)) queue.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(158)), BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(166))));
            if (page[0] == 255) break;
        }
        var seen = new HashSet<uint>();
        if (queue.Count != 1) return false;
        while (queue.TryDequeue(out var node))
        {
            if (!seen.Add(node.Lba) || seen.Count > 4096 || node.Length is 0 or > 16777216) return false;
            for (long sector = 0; sector < (node.Length + 2047L) / 2048; sector++)
            {
                var page = Read(node.Lba + sector); if (page is null) return false;
                for (int at = 0; at < 2048 && page[at] != 0;)
                {
                    int length = page[at];
                    if (length < 34 || at + length > 2048 || page[at + 32] + 33 > length) return false;
                    var row = page.AsSpan(at, length).ToArray(); record(node.Lba, row);
                    if ((row[25] & 2) != 0 && !(row[32] == 1 && row[33] < 2))
                        queue.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(2)), BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(10))));
                    at += length;
                }
            }
        }
        return true;
    }
}
