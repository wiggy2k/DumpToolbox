namespace DumpToolbox.Core;

/// <summary>One coupled case-sensitive namespace and native root-parent template candidate.</summary>
public sealed class DicJolietLoggedParentOrderingRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryCaseFoldAsync(inspection, imagePath, matches, sourceDirectory, current,
            baseline, progress, cancellationToken, loggedParentCaseSensitive: true);
}
