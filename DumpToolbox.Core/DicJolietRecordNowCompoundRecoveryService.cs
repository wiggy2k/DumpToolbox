namespace DumpToolbox.Core;

/// <summary>One build/profile-selected versioned native layout with supported parent timestamps.</summary>
public sealed class DicJolietRecordNowCompoundRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,string imagePath,
        IReadOnlyDictionary<string,SkeletonSourceMatch> matches,string sourceDirectory,
        DicJolietNameUpdateResult current,HashCalculationResult baseline,IProgress<string>? progress=null,
        CancellationToken cancellationToken=default)
        => new DicJolietLowercaseNativeLayoutRecoveryService().TryRecoverLayoutAsync(inspection,imagePath,
            matches,sourceDirectory,current,baseline,false,progress,cancellationToken,recordNowCompound:true);
}
