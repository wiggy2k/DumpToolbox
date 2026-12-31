using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>Hash-only preservation of a terminal NUL explicitly supplied in escaped source filenames.</summary>
public sealed class DicJolietSourceNullRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering is not { } records || current.PathTableOrdering is not { } tables ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.Entries.Any(e => !e.IsSpecial && !e.IsEmpty && e.RequiresSource && !matches.ContainsKey(e.Path))) return null;
        string root = Path.GetFullPath(sourceDirectory) + Path.DirectorySeparatorChar;
        var nullNames = matches.Values.Where(m => !string.IsNullOrWhiteSpace(m.SourcePath) &&
            m.SourcePath.StartsWith(root, StringComparison.OrdinalIgnoreCase) && m.SourceImageLba is null &&
            m.SourceImageExtents is not { Count: > 0 } && m.GeneratedPayload is null && !m.IsXa).Select(m => (Match: m,
            Actual: DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, m.SourcePath)).Replace('\\', '/')))
            .Where(m => m.Actual.Contains('\0')).ToArray();
        if (nullNames.Length == 0) return null;
        var candidateMatches = matches.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var item in nullNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = item.Match;
            string relative = item.Actual;
            string matchedRelative = DiscExtractionHostNames.DecodePath(match.SourceRelativePath ?? "").Replace('\\', '/');
            if (relative[0] == '/' || relative[^1] != '\0' || relative.Count(c => c == '\0') != 1 ||
                relative[..^1].Any(char.IsControl) || relative.Split('/').Any(c => c.Length == 0 || c is "." or "..") ||
                string.IsNullOrWhiteSpace(match.SourceRelativePath) ||
                !new[] { relative, relative[..^1] }.Contains(matchedRelative, StringComparer.OrdinalIgnoreCase) ||
                match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } || match.GeneratedPayload is not null || match.IsXa ||
                !Path.GetFullPath(match.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(match.SourcePath) || (File.GetAttributes(match.SourcePath) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(match.SourcePath).Length != match.Entry.DataLength ||
                !DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, match.SourcePath)).Replace('\\', '/').Equals(relative, StringComparison.Ordinal) ||
                !DicLogImportService.MatchedJolietPathCanBeUsed(relative, match.Entry.IsoOriginalPath ?? match.Entry.Path, match.MatchMethod, false)) return null;
            // Matching deliberately normalizes text paths. Restore this byte only
            // from the canonical reversible filename, preserving the same proven
            // source file, primary identity and payload assignment.
            candidateMatches[match.Entry.Path] = match with { SourceRelativePath = relative };
        }
        var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
        // The source name itself supplies the NUL. No omitted name byte is guessed,
        // and no original supplementary metadata is read as reconstruction input.
        foreach (var tableOrder in new[] { tables, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier }.Distinct())
        foreach (bool reserve in new[] { false, true })
        foreach (bool versions in new[] { true, false })
        {
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(active, candidateMatches, sourceDirectory, false,
                new(records, tableOrder, versions, JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: reserve, PreserveSourceNullSuffix: true), cancellationToken);
            if (!preview.Update.Updated || preview.Patches.Count is 0 or > 4096) continue;
            var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline, preview.Update, preview.Patches, cancellationToken);
            bool prefixesUsed = false;
            if (result is null && DicJolietTablePrefixRecoveryService.AppendPrefixes(active, imagePath, preview.Patches, cancellationToken) is { } combined)
            {
                result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline, preview.Update, combined, cancellationToken);
                prefixesUsed = result is not null;
            }
            if (result is null) continue;
            progress?.Report($"JOLIET SOURCE NUL: Preserved terminal NULs explicitly supplied in {nullNames.Length:N0} reversible source filenames; reserved terminators {reserve}; path-table order {tableOrder}; table prefixes {prefixesUsed}; size and every supplied target hash match.");
            return result;
        }
        return null;
    }
}
