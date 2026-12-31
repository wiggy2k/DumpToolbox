using System.Buffers.Binary;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>Hash-gated SDK table-prefix residue in otherwise unclaimed primary allocation padding.</summary>
public sealed class DicJolietTablePrefixRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 || inspection.BaseLba != 0 ||
            !current.Updated || current.RecordOrdering is not { } records || current.PathTableOrdering is not { } tables ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.Entries.Any(e => !e.IsSpecial && !e.IsEmpty && e.RequiresSource && !matches.ContainsKey(e.Path))) return null;
        // Reject unrelated mastering geometry before another source-tree preview.
        if (AppendPrefixes(inspection, imagePath, [], token) is null) return null;
        foreach (bool reserve in new[] { false, true })
        foreach (bool versions in new[] { true, false })
        {
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null },
                matches, sources, false, new(records, tables, versions, JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: reserve), token);
            if (!preview.Update.Updated) continue;
            var combined = AppendPrefixes(inspection, imagePath, preview.Patches, token);
            if (combined is null) return null;
            var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline, preview.Update, combined, token);
            if (result is not null)
            {
                progress?.Report("JOLIET TABLE PREFIX: Generated supplementary prefixes in primary table padding match size and every supplied target hash.");
                return result;
            }
        }
        return null;
    }

    internal static IReadOnlyList<ImageBytePatch>? AppendPrefixes(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyList<ImageBytePatch> metadata, CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 || metadata.Count > 4096 ||
            metadata.Any(p => p.Offset % 2352 != 0 || p.Original.Length != 2352 || p.Replacement.Length != 2352) ||
            metadata.Select(p => p.Offset).Distinct().Count() != metadata.Count) return null;
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        using var input = File.OpenRead(imagePath); if (input.Length != inspection.SectorCount * 2352) return null;
        byte[]? Read(long lba, bool overlay = false)
        {
            token.ThrowIfCancellationRequested(); if (lba < 0 || lba >= inspection.SectorCount) return null;
            var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
            if (DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame) < 0) return null;
            if (overlay && metadata.FirstOrDefault(p => p.Offset == lba * 2352) is { } patch)
            { if (!patch.Original.AsSpan().SequenceEqual(frame)) return null; frame = patch.Replacement.ToArray(); }
            var check = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(check);
            return check.AsSpan().SequenceEqual(frame) ? frame : null;
        }
        uint Le(byte[] b, int p) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p));
        uint Be(byte[] b, int p) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p));
        byte[]? primary = null, supplementary = null;
        foreach (var capture in known.OrderBy(p => p.Key).Where(p => p.Key is >= 16 and < 80))
        {
            var data = capture.Value.Data;
            if (data.Length != 2048 || capture.Value.Known is null || !capture.Value.Known.All(b => b) ||
                !data.AsSpan(1, 5).SequenceEqual("CD001"u8) || data[6] != 1) continue;
            if (data[0] is not (1 or 2)) continue;
            var frame = Read(capture.Key); if (frame is null || !frame.AsSpan(DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame), 2048).SequenceEqual(data)) return null;
            if (data[0] == 1) { if (primary is not null && !primary.AsSpan().SequenceEqual(data)) return null; primary = data; }
            else if (data[88] == '%' && data[89] == '/' && data[90] is 64 or 67 or 69)
            { if (supplementary is not null) return null; supplementary = data; }
        }
        if (primary is null || supplementary is null || !DicJolietPairedLayoutRecoveryService.HasMarker(primary) ||
            new[] { primary, supplementary }.Any(d => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(128)) != 2048 ||
                BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(130)) != 2048 || Le(d, 158) != Be(d, 162) || Le(d, 166) != Be(d, 170)) ||
            Le(primary, 132) is < 10 or > 2048 || Le(supplementary, 132) is <= 2048 or > 4096 ||
            Le(primary, 132) != Be(primary, 136) || Le(supplementary, 132) != Be(supplementary, 136) ||
            Le(primary, 144) != 0 || Be(primary, 152) != 0 || Le(supplementary, 144) != 0 || Be(supplementary, 152) != 0 ||
            Le(supplementary, 158) != Le(primary, 158) + (Le(primary, 166) + 2047L) / 2048) return null;
        var protection = DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null }, token);
        var prefixes = new List<ImageBytePatch>(); var allowed = new HashSet<long>();
        foreach (bool big in new[] { false, true })
        {
            long p = big ? Be(primary, 148) : Le(primary, 140), s = big ? Be(supplementary, 148) : Le(supplementary, 140), gap = p + 1;
            if (p == 0 || s != p + 2 || !allowed.Add(gap) || metadata.Any(m => m.Offset / 2352 == gap) ||
                inspection.DicLoggedFill55ExceptHeaderLbas?.Contains(gap) == true || inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(gap) == true ||
                inspection.DicMode2Form1QFaultLbas?.Contains(gap) == true || inspection.NoEdcLbas?.Contains(gap) == true ||
                inspection.DicBlockIndicatorLbas.Contains(gap) || inspection.DicMode1ReservedOverrides.ContainsKey(gap) ||
                known.TryGetValue(gap, out var k) && k.Known?.Any(b => b) == true || protection.Contains(gap) ||
                inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 }
                    ? e.Extents.Any(x => gap >= x.ExtentLba && gap < x.ExtentLba + (x.DataLength + 2047) / 2048)
                    : gap >= e.ExtentLba && gap < e.ExtentLba + (e.DataLength + 2047) / 2048))) return null;
            var original = Read(gap); var page = Read(s, true); if (original is null || page is null) return null;
            int u = DicJolietPathTableOrderingRecoveryService.PayloadOffset(original), v = DicJolietPathTableOrderingRecoveryService.PayloadOffset(page);
            if (original.AsSpan(u, 2048).ContainsAnyExcept((byte)0) || page[v] != 1 || page[v + 1] != 0 || page[v + 8] != 0 ||
                (big ? Be(page, v + 2) : Le(page, v + 2)) != Le(supplementary, 158) ||
                (big ? BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(v + 6)) : BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(v + 6))) != 1) return null;
            var replacement = original.ToArray(); page.AsSpan(v, 2048).CopyTo(replacement.AsSpan(u));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement);
            prefixes.Add(new(gap * 2352, original, replacement));
        }
        if (prefixes.Any(p => !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(inspection, p, allowed, protection, known))) return null;
        return metadata.Concat(prefixes).OrderBy(p => p.Offset).ToArray();
    }
}
