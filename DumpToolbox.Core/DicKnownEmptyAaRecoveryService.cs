namespace DumpToolbox.Core;

/// <summary>One native-role-proven correction of inherited Apple AA dot tails.</summary>
public sealed class DicKnownEmptyAaRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryKnownEmptyAsync(inspection, imagePath, matches, sourceDirectory, current, baseline, progress, cancellationToken);

    internal static bool IsKnownEmptyDot(byte[] record, byte identifier, byte[] captured, bool[] known, int offset)
        => DicJolietNativeNamespace.IsKnownEmptyDot(record, identifier, captured, known, offset);
}
