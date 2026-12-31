using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

public sealed partial class DicJolietExactFitRecoveryService
{
    // Called only after the existing exact-fit observer found one suffix policy
    // and the ordinary terminator candidate failed its complete-image CRC.
    private static async Task<HashCalculationResult?> TryNativeTableCompositionAsync(SkeletonInspectionResult inspection,
        string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources,
        DicJolietNameUpdateResult current, HashCalculationResult baseline, bool versions,
        IProgress<string>? progress, CancellationToken token)
    {
        if (inspection.BaseLba != 0 || inspection.DicHfsPartitions is { Count: > 0 } ||
            current.PathTableOrdering == JolietPathTableOrdering.PreservePrimaryDirectoryOrder ||
            current.RecordOrdering is not { } records || baseline.FileLength != inspection.SectorCount * 2352 ||
            new FileInfo(imagePath).Length != baseline.FileLength || !Directory.Exists(sources) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsSpecial && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;
        try
        {
            if (DicLogImportService.ReadLoggedPrimaryPathTable(inspection, token).Length == 0) return null;
            string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var stamps = new List<(string Path, long Length, DateTime Time)>();
            foreach (var match in matches.Values)
            {
                token.ThrowIfCancellationRequested();
                if (match.Entry.IsSpecial || match.Entry.IsEmpty) continue;
                if (match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                    match.GeneratedPayload is not null || match.CatalogueSource is not null || match.SourceZeroPaddingBytes != 0 ||
                    !File.Exists(match.SourcePath) || !Path.GetFullPath(match.SourcePath).StartsWith(root, comparison)) return null;
                var file = new FileInfo(match.SourcePath);
                if (file.Length != match.Entry.DataLength) return null;
                for (FileSystemInfo? node = file; node is not null;
                     node = node is FileInfo f ? f.Directory : ((DirectoryInfo)node).Parent)
                    if ((node.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                stamps.Add((file.FullName, file.Length, file.LastWriteTimeUtc));
            }
            if (stamps.Count == 0) return null;
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var variation = new JolietNamingVariation(records, JolietPathTableOrdering.PreservePrimaryDirectoryOrder,
                versions, JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: true);
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(active, matches, sources,
                false, variation, token);
            if (!preview.Update.Updated || preview.Patches.Count is 0 or > 4096) return null;
            var primary = DicLogImportService.ReadPrimaryFilesystemProtection(active, token);
            var known = DicLogImportService.ReadFillEvidence(active, token);
            var cells = preview.Patches.Select(p => p.Offset / 2352).ToHashSet();
            if (preview.Patches.Any(p => !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, cells, primary, known))) return null;
            var screen = new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
            if (screen.Calculate(preview.Patches) != Convert.ToUInt32(inspection.ExpectedImageCrc32, 16) ||
                stamps.Any(s => !File.Exists(s.Path) || new FileInfo(s.Path) is var f &&
                    (f.Length != s.Length || f.LastWriteTimeUtc != s.Time))) return null;
            var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline,
                preview.Update, preview.Patches, token);
            if (result is not null)
                progress?.Report("EXACT FIT/NATIVE TABLE: Kept record ordering, reserved the sector terminator and retained logged primary path-table numbering; size and every supplied target hash match. This is a hash-selected combination, not a writer default.");
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException)
        { progress?.Report("EXACT FIT/NATIVE TABLE: Candidate declined: " + error.Message); return null; }
    }
}
