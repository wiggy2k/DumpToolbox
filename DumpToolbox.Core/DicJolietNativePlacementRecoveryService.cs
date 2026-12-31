namespace DumpToolbox.Core;

/// <summary>One native-geometry placement candidate retaining the current namespace policy.</summary>
public sealed class DicJolietNativePlacementRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,string imagePath,
        IReadOnlyDictionary<string,SkeletonSourceMatch> matches,string sourceDirectory,
        DicJolietNameUpdateResult current,HashCalculationResult baseline,IProgress<string>? progress=null,
        CancellationToken cancellationToken=default)
        => new DicJolietLowercaseNativeLayoutRecoveryService().TryRecoverLayoutAsync(inspection,imagePath,
            matches,sourceDirectory,current,baseline,false,progress,cancellationToken);
}
