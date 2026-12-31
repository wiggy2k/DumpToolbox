namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    private static Task<HashCalculationResult?> TryDicSourceFileRecoveryAsync(
        SkeletonInspectionResult inspection, string fileSource, string baseline, string scratch,
        IProgress<string>? progress, CancellationToken token)
        => DicSourceFileRecoveryService.TryRecoverAsync(inspection, fileSource, baseline, scratch, progress, token);
}