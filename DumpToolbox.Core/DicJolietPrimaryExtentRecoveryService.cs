using System.Globalization;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One logged primary-numbering candidate for a complete paired Joliet tree.</summary>
public sealed class DicJolietPrimaryExtentRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryPrimaryExtentAsync(inspection, imagePath, matches, sourceDirectory,
            current, baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    public async Task<HashCalculationResult?> TryPrimaryExtentAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering != JolietRecordOrdering.CaseSensitiveUcs2Identifier ||
            current.PathTableOrdering is not (JolietPathTableOrdering.CaseInsensitiveUcs2Identifier or JolietPathTableOrdering.CaseSensitiveUcs2Identifier) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is { } profile && (profile.RecordOrdering is not null || profile.PathTableOrdering is not null) ||
            inspection.Entries.Any(e => !e.IsSpecial && !e.IsEmpty && e.RequiresSource && !matches.ContainsKey(e.Path))) return null;
        var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
        try
        {
            // Most layouts are not paired. Check their two root addresses
            // before parsing every captured directory or revisiting sources.
            if (!HasPairedPrimaryRoot(active, token)) return null;
            var native = ReadNative(active, token, extended: true);
            if (native is null) { progress?.Report("JOLIET PRIMARY EXTENTS: Complete captured primary namespace unavailable.");return null; }
            if (!DicJolietPairedLayoutRecoveryService.HasMarker(native.Pvd) || native.Svd[156] != 34 || native.Directories.Count < 3 ||
                native.Files.Any(f => !System.Text.Encoding.ASCII.GetString(f.Record, 33, f.Record[32]).EndsWith(";1", StringComparison.Ordinal)) ||
                Le(native.Svd, 158) != native.Directories[0].Extent + (native.Directories[0].Length + 2047L) / 2048) return null;
            var importer = new DicLogImportService();
            foreach (bool reserveTerminator in new[] { false, true })
            {
                var preview = await importer.PreviewMatchedJolietVariationAsync(active, matches, sources, false,
                    new(current.RecordOrdering.Value, JolietPathTableOrdering.PreservePrimaryDirectoryOrder, true,
                        JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: reserveTerminator), token);
                if (!preview.Update.Updated || preview.Patches.Count is 0 or > SectorBudget)
                { progress?.Report("JOLIET PRIMARY EXTENTS: Native-numbering preview unavailable: " + string.Join(" | ", preview.Update.Warnings));continue; }
                uint candidateCrc = new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches);
                if (candidateCrc != expected) { progress?.Report($"JOLIET PRIMARY EXTENTS: Native-numbering candidate (reserve terminator {reserveTerminator}) CRC32 {candidateCrc:x8} differs from target; no full file validation or materialization needed.");continue; }
                // Complete source ancestry and live bytes are checked only after the
                // cheap CRC screen, avoiding another full file pass on failed trials.
                var source = await ObserveSources(active, native, matches, sources, token, extended: true);
                if (source is null) { progress?.Report("JOLIET PRIMARY EXTENTS: Complete source/native ownership could not be proven.");return null; }
                var after = ReadNamespace(active, native, source, preview.Patches, token, extended: true);
                if (after is null || !after.Versions || after.Nodes.Count != native.Directories.Count) return null;
                for (int n = 0; n < native.Directories.Count; n++)
                {
                    var primary = native.Directories[n];var supplementary = after.Nodes[n];
                    if (supplementary.Path != source.Parents[primary.Path] ||
                        supplementary.Extent != primary.Extent + (primary.Length + 2047L) / 2048) return null;
                }
                var allowed = DeclaredBridgeCells(active, native, after);
                if (allowed is null || preview.Patches.Any(p => UnsupportedRawRecipes(active).Contains(p.Offset / 2352) ||
                    !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, allowed, native.Primary, native.Known))) return null;
                progress?.Report($"JOLIET PRIMARY EXTENTS: Testing one native-numbering candidate for {after.Nodes.Count:N0} paired directories; record order and file payloads remain unchanged.");
                var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline, preview.Update, preview.Patches, token);
                if (result is not null) progress?.Report("JOLIET PRIMARY EXTENTS: Primary directory numbering and paired locations match size and every supplied target hash.");
                return result;
            }
            return null;
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
        { progress?.Report("JOLIET PRIMARY EXTENTS: Evidence declined: " + error.Message);return null; }
    }

    private static bool HasPairedPrimaryRoot(SkeletonInspectionResult inspection, CancellationToken token)
    {
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath);byte[]? primary = null;
        for (long lba = 16; lba < Math.Min(80, inspection.SectorCount); lba++)
        {
            var d = Payload(input, inspection.SectorCount, lba, token);
            if (d is null || !d.AsSpan(1, 5).SequenceEqual("CD001"u8) || d[6] != 1) return false;
            if (d[0] == 1) primary = d;
            if (d[0] == 2 && primary is not null && d[156] == 34 &&
                Le(primary, 166) > 0 && Both(primary, 158) && Both(primary, 166) && Both(d, 158))
                return Le(d, 158) == Le(primary, 158) + (Le(primary, 166) + 2047L) / 2048;
            if (d[0] == 255) return false;
        }
        return false;
    }

}
