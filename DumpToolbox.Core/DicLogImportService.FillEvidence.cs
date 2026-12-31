namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> ReadFillEvidence(
        SkeletonInspectionResult inspection, CancellationToken token)
    {
        string? path = inspection.CompanionPaths?.FirstOrDefault(path => Path.GetFileName(path)
            .EndsWith("_mainInfo.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(path));
        if (path is null) return new Dictionary<long, (byte[], bool[])>();
        var result = ParseMainInfoOffsetEvidence(path, token).Payloads.ToDictionary(pair => pair.Key,
            pair => ((byte[])pair.Value.Data.Clone(), (bool[])pair.Value.Known.Clone()));
        foreach (var pair in ParseMainInfoMetadata(path, token))
            result[pair.Key] = (pair.Value, Enumerable.Repeat(true, 2048).ToArray());
        return result;
    }

    internal static IReadOnlySet<long> ReadFilesystemProtection(SkeletonInspectionResult inspection, CancellationToken token)
        => DiscoverPrimaryIsoMetadataLbas(inspection, token).Concat(DiscoverJolietMetadataLbas(inspection, token)).ToHashSet();

    internal static IReadOnlySet<long> ReadPrimaryFilesystemProtection(SkeletonInspectionResult inspection, CancellationToken token)
        => DiscoverPrimaryIsoMetadataLbas(inspection, token);
}
