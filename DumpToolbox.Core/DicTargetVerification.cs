namespace DumpToolbox.Core;

public static class DicTargetVerification
{
    public static bool HasExpectedHashes(SkeletonInspectionResult inspection) =>
        !string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
        !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) ||
        !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1);

    public static bool MatchesSize(SkeletonInspectionResult inspection, HashCalculationResult hashes) =>
        inspection.SectorCount >= 0 && inspection.SectorSize > 0 &&
        inspection.SectorCount <= long.MaxValue / inspection.SectorSize &&
        hashes.FileLength == inspection.SectorCount * inspection.SectorSize;

    // Callers decide which hashes must be present before trying a recovery.
    public static bool MatchesHashes(SkeletonInspectionResult inspection, HashCalculationResult hashes,
        Action<string, string, string?, bool>? report = null)
    {
        bool Check(string algorithm, string? expected)
        {
            if (string.IsNullOrWhiteSpace(expected)) return true;
            bool match = hashes.Hashes.TryGetValue(algorithm, out var actual) &&
                actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
            report?.Invoke(algorithm, expected, actual, match);
            return match;
        }

        // Report every supplied hash even when an earlier comparison fails.
        return Check("CRC32", inspection.ExpectedImageCrc32) &
               Check("MD5", inspection.ExpectedImageMd5) &
               Check("SHA-1", inspection.ExpectedImageSha1);
    }
}
