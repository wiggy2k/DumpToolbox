namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static byte[] ReadLoggedPrimaryPathTable(SkeletonInspectionResult inspection, CancellationToken token)
    {
        var volume = ParseVolumeDescription(inspection.HashPath, token);
        return volume.PrimaryPathTableRecords.Count == 0 ? [] : BuildIsoPathTable(volume.PrimaryPathTableRecords, true);
    }
}
