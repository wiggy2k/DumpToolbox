namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    private static SkeletonContentEntry BoundRedumperFileToImage(
        SkeletonContentEntry entry, long baseLba, long sectorCount)
    {
        if (entry.IsSpecial || entry.DataLength <= 0)
            return entry;
        long end = checked(baseLba + sectorCount);
        if (entry.ExtentLba < baseLba || entry.ExtentLba >= end)
            return entry with { CanRestore = false, IsoDeclaredDataLength = entry.DataLength };

        long available = checked((end - entry.ExtentLba) * CookedSectorSize);
        if (entry.DataLength <= available)
            return entry;

        // The ordinary Redumper hash proves the stored Form 1 prefix. Do not
        // infer an XA/Form 2 byte count or flatten an ambiguous extent map.
        if (!string.IsNullOrWhiteSpace(entry.XaSha1) || entry.Extents is { Count: > 0 } ||
            entry.AlternateIsoRecords is { Count: > 0 })
            return entry with { CanRestore = false, IsoDeclaredDataLength = entry.DataLength };

        return entry with
        {
            DataLength = available,
            IsoDeclaredDataLength = entry.DataLength,
            PhysicalSectorCount = available / CookedSectorSize
        };
    }

    private static IReadOnlyList<SkeletonSourceImageExtent> ReadableSourcePrefix(
        IReadOnlyList<SkeletonSourceImageExtent> extents, long baseLba, long sectorCount,
        long maximumLength = long.MaxValue)
    {
        var result = new List<SkeletonSourceImageExtent>();
        long end = checked(baseLba + sectorCount), left = maximumLength;
        foreach (SkeletonSourceImageExtent extent in extents)
        {
            if (left <= 0 || extent.Lba < baseLba || extent.Lba >= end)
                break;
            long take = Math.Min(left, Math.Min(extent.Length, checked((end - extent.Lba) * CookedSectorSize)));
            if (take > 0)
                result.Add(new SkeletonSourceImageExtent(extent.Lba, take));
            left -= take;
            if (take < extent.Length)
                break; // Missing middle data must never be joined to a later extent.
        }
        return result;
    }
}
