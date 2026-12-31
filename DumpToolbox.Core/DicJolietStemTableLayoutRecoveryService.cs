using System.Globalization;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>Composes stem ordering, independent table numbering and a safe SVD-anchored directory window.</summary>
public sealed class DicJolietStemTableLayoutRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory,
        DicJolietNameUpdateResult current, HashCalculationResult baseline,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize != 2352 || inspection.DicHfsPartitions is { Count: > 0 } ||
            !current.Updated || current.PathTableOrdering is not { } tables ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) ||
            new FileInfo(imagePath).Length != baseline.FileLength || !Directory.Exists(sourceDirectory) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            inspection.Entries.Any(e => !e.IsSpecial && e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;
        try
        {
            string root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var stamps = new List<(string Path, long Length, DateTime Utc)>();
            foreach (var match in matches.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (match.Entry.IsSpecial || match.Entry.IsEmpty) continue;
                if (match.IsXa || match.GeneratedPayload is not null || match.CatalogueSource is not null ||
                    match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } || match.SourceZeroPaddingBytes != 0 ||
                    string.IsNullOrWhiteSpace(match.SourcePath) || !File.Exists(match.SourcePath) ||
                    !Path.GetFullPath(match.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    !NoLinks(match.SourcePath)) return null;
                var file = new FileInfo(match.SourcePath);
                if (file.Length != match.Entry.DataLength) return null;
                stamps.Add((file.FullName, file.Length, file.LastWriteTimeUtc));
            }
            if (stamps.Count == 0 || !NoLinks(sourceDirectory)) return null;
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var primary = DicLogImportService.ReadPrimaryFilesystemProtection(active, cancellationToken);
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            var screen = new ImageCrc32Patches(baseline.FileLength, initial);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var table in new[] { tables, JolietPathTableOrdering.CaseSensitiveUcs2Identifier,
                         JolietPathTableOrdering.PreservePrimaryDirectoryOrder }.Distinct())
            foreach (bool versions in new[] { true, false })
            {
                cancellationToken.ThrowIfCancellationRequested();
                var policy = new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveFilenameStemIdentifier,
                    table, versions, JolietNameShortening.Preserve, false,
                    DirectoryAllocation: JolietDirectoryAllocation.ContiguousPathTable);
                var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(active, matches,
                    sourceDirectory, false, policy, cancellationToken);
                if (!preview.Update.Updated || preview.Patches.Count is 0 or > 4096) continue;
                var cells = preview.Patches.Select(p => p.Offset / 2352).ToHashSet();
                if (preview.Patches.Any(p => !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, cells, primary, known)) ||
                    !seen.Add(DicCombinedMetadata.CandidateFingerprint(preview.Patches)) ||
                    screen.Calculate(preview.Patches) != wanted) continue;
                if (!Unchanged(stamps)) return null;
                var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline,
                    preview.Update, preview.Patches, cancellationToken);
                if (result is null) continue;
                progress?.Report($"JOLIET STEM/TABLE LAYOUT: Case-sensitive filename stems, independent {table} tables and contiguous path-table directory allocation; versions {versions}. Size and every supplied target hash match. This is a hash-selected combination, not a writer default.");
                return result;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException)
        {
            progress?.Report("JOLIET STEM/TABLE LAYOUT: Candidate declined: " + error.Message);
            return null;
        }
    }

    private static bool Unchanged(IEnumerable<(string Path, long Length, DateTime Utc)> files)
        => files.All(f => File.Exists(f.Path) && new FileInfo(f.Path) is var info &&
            info.Length == f.Length && info.LastWriteTimeUtc == f.Utc);

    private static bool NoLinks(string path)
    {
        for (FileSystemInfo? node = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path); node is not null;
             node = node is FileInfo file ? file.Directory : ((DirectoryInfo)node).Parent)
            if ((node.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}
