using System.Globalization;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One joint namespace candidate when a bounded raw tail is independently selected by native logs.</summary>
public sealed class DicLoggedTailNamespaceRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, bool forceMatchedJolietNames = false, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!current.Updated || current.RecordOrdering is null || current.PathTableOrdering is null ||
            !Directory.Exists(sources) || !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path)))
            return null;

        var tail = DicRepeatedAddressTailRecoveryService.Preview(inspection, imagePath, cancellationToken);
        if (tail.Count == 0)
            return null;

        var policy = new JolietNamingVariation(current.RecordOrdering.Value, current.PathTableOrdering.Value,
            true, JolietNameShortening.Preserve, false, DirectoryAllocation: JolietDirectoryAllocation.ContiguousPathTable);
        var names = await new DicLogImportService().PreviewMatchedJolietVariationAsync(inspection, matches, sources,
            forceMatchedJolietNames, policy, cancellationToken);
        if (!names.Update.Updated || names.Patches.Count is 0 or >256 ||
            !DicCombinedMetadata.TryCombine(names.Patches, tail, out var patches))
            return null;

        var verified = await DicPowerIsoRecoveryService.VerifyCandidateAsync(
            inspection, imagePath, baseline, names.Update, patches, cancellationToken);
        if (verified is not null)
            progress?.Report("DIC LOGGED TAIL/NAMESPACE: Versioned Joliet identifiers and contiguous path-table allocation combined with the independently logged repeated-address tail match size and every supplied target hash.");
        return verified;
    }
}
