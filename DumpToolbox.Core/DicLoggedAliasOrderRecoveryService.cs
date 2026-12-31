using System.Text.RegularExpressions;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One logged-order candidate when DOS aliases explain a long-name sorting inversion.</summary>
public sealed class DicLoggedAliasOrderRecoveryService
{
    internal static bool HasAliasInversion(IEnumerable<(string Primary, string Source)> mappings)
    {
        static string Parent(string p) => p.Replace('\\', '/')[..Math.Max(0, p.Replace('\\', '/').LastIndexOf('/'))];
        static string Leaf(string p) => p.Replace('\\', '/').Split('/').Last().Split(';')[0];
        static bool Alias(string p) => Regex.IsMatch(Leaf(p), @"^[^.~]{1,6}~[1-9]\d*(?:\.[^.]+)?$", RegexOptions.CultureInvariant);
        foreach (var directory in mappings.GroupBy(m => Parent(m.Primary), StringComparer.OrdinalIgnoreCase))
        {
            var ordered = directory.OrderBy(m => Leaf(m.Primary), StringComparer.OrdinalIgnoreCase).ToArray();
            for (int n = 1; n < ordered.Length; n++)
                if ((Alias(ordered[n - 1].Primary) || Alias(ordered[n].Primary)) &&
                    StringComparer.OrdinalIgnoreCase.Compare(Leaf(ordered[n - 1].Source), Leaf(ordered[n].Source)) > 0)
                    return true;
        }
        return false;
    }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        IProgress<string>? progress = null, CancellationToken token = default)
    {
        if (!current.Updated || current.RecordOrdering != JolietRecordOrdering.CaseInsensitiveUcs2Identifier ||
            current.PathTableOrdering is not { } tables || inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is not null) return null;
        var ordinary = matches.Values.Where(m => !m.Entry.IsSpecial && m.Entry.DataLength > 0).ToArray();
        if (ordinary.Any(m => string.IsNullOrWhiteSpace(m.SourceRelativePath) ||
            !DicLogImportService.MatchedJolietPathCanBeUsed(m.SourceRelativePath, m.Entry.IsoOriginalPath ?? m.Entry.Path, m.MatchMethod, false)) ||
            !HasAliasInversion(ordinary.Select(m => (m.Entry.IsoOriginalPath ?? m.Entry.Path, m.SourceRelativePath!)))) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".logged-alias-order";
        try
        {
            var importer = new DicLogImportService();
            var update = await importer.CreateMatchedJolietOrderingCandidateAsync(inspection, matches, sourceDirectory, false,
                imagePath, candidate, JolietRecordOrdering.PreservePrimaryRecordOrder, tables, cancellationToken: token);
            if (!update.Updated || new FileInfo(candidate).Length != new FileInfo(imagePath).Length) return null;
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) || hashes.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
            if (!Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET: DOS-alias sorting inversion justified one logged primary-record-order candidate; every supplied target hash matches.");
            return hashes;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
