namespace DumpToolbox.Core;

/// <summary>Reference-side assessment only; reference bytes are never a reconstruction input.</summary>
public static class DicRebuildDifferenceAssessment
{
    public static int? GetFileEndSlackOffset(SkeletonInspectionResult inspection, long lba)
    {
        int? result = null;
        foreach (var entry in inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0))
        {
            var extents = entry.Extents is { Count: > 0 } ? entry.Extents :
                new[] { new SkeletonExtentSegment(entry.ExtentLba, entry.DataLength,
                    entry.PhysicalSectorCount > 0 ? entry.PhysicalSectorCount : (entry.DataLength + 2047) / 2048, entry.ContainsMode2Form2) };
            foreach (var extent in extents)
            {
                long sectors = extent.PhysicalSectorCount > 0 ? extent.PhysicalSectorCount : (extent.DataLength + 2047) / 2048;
                if (lba < extent.ExtentLba || lba >= extent.ExtentLba + sectors) continue;
                // Do not mistake an intermediate fragment or an overlapping
                // file's live bytes for unused EOF space.
                int end = (int)(extent.DataLength % 2048);
                if (extent.ContainsMode2Form2 || sectors != (extent.DataLength + 2047) / 2048 ||
                    extents.Count() != 1 || extent.DataLength != entry.DataLength || end == 0 ||
                    lba != extent.ExtentLba + extent.DataLength / 2048 || result is int prior && prior != end) return null;
                result = end;
            }
        }
        return result ?? (IsIndependentEmptyFileSector(inspection, lba) ? 2040 : null);
    }

    internal static bool IsIndependentEmptyFileSector(SkeletonInspectionResult inspection, long lba)
    {
        if (lba < inspection.BaseLba || lba >= inspection.BaseLba + inspection.SectorCount ||
            !inspection.Entries.Any(e => !e.IsSpecial && e.DataLength == 0 && (e.IsoFileFlags & 2) == 0 && e.ExtentLba == lba)) return false;
        return !inspection.Entries.Any(e => e.DataLength > 0 && (e.Extents is { Count: > 0 }
            ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + Math.Max(x.PhysicalSectorCount, (x.DataLength + 2047) / 2048))
            : lba >= e.ExtentLba && lba < e.ExtentLba + Math.Max(e.PhysicalSectorCount, (e.DataLength + 2047) / 2048)));
    }
    public static bool IsOnlyCanonicalFileEndSlackDifference(byte[] reference, byte[] rebuilt, int validPayloadBytes)
    {
        if (reference.Length != 2352 || rebuilt.Length != 2352 || validPayloadBytes is <= 0 or >= 2048 ||
            reference[15] != rebuilt[15] || reference[15] is not (1 or 2)) return false;
        int user = reference[15] == 1 ? 16 : 24;
        if (user == 24 && ((reference[18] & 32) != 0 || !reference.AsSpan(16, 4).SequenceEqual(reference.AsSpan(20, 4)))) return false;
        if (!reference.AsSpan(0, user + validPayloadBytes).SequenceEqual(rebuilt.AsSpan(0, user + validPayloadBytes))) return false;
        if (user == 16 && !reference.AsSpan(2068, 8).SequenceEqual(rebuilt.AsSpan(2068, 8))) return false;
        if (reference.AsSpan(user + validPayloadBytes, 2048 - validPayloadBytes)
            .SequenceEqual(rebuilt.AsSpan(user + validPayloadBytes, 2048 - validPayloadBytes))) return false;
        // Only derived protection changes are allowed outside the slack. An
        // independent checksum/parity anomaly must retain the normal search.
        foreach (var frame in new[] { reference, rebuilt })
        {
            var canonical = (byte[])frame.Clone();
            SkeletonResurrectionService.RebuildForm1ProtectionFields(canonical);
            if (!canonical.AsSpan().SequenceEqual(frame)) return false;
        }
        return true;
    }
}
