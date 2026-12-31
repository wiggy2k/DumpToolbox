namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    private static void ValidateAssociatedHashCoverage(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches)
    {
        if (inspection.SourceKind != SkeletonSourceKind.Redumper) return;
        foreach (var family in inspection.Entries.Where(e => e.RedumperSha1Candidates is { Count: > 0 })
                     .GroupBy(e => e.ManifestPath ?? e.IsoOriginalPath ?? e.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (family.Any(e => !e.IsEmpty && !matches.ContainsKey(e.Path))) continue;
            var required = family.SelectMany(e => e.RedumperSha1Candidates!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var accounted = family.Where(e => matches.ContainsKey(e.Path)).Select(e => matches[e.Path].Entry.Sha1 ?? "")
                .Concat(family.Where(e => e.IsEmpty).Select(_ => EmptySha1)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!required.IsSubsetOf(accounted))
                throw new InvalidDataException($"Associated file '{family.Key}' has source assignments that do not account for every distinct native SHA-1. Supply sources for the separate physical records.");
        }
    }

    private static void AddRedumperFileHashes(
        Dictionary<string, List<(SkeletonContentEntry Entry, bool Xa)>> expected, SkeletonContentEntry entry)
    {
        // Matching length plus actual content resolves repeated native pathname
        // hashes; list order cannot identify a resource/associated fork.
        foreach (string sha in (entry.RedumperSha1Candidates ?? []).Append(entry.Sha1 ?? "")
                     .Where(h => IsSha1(h) && !h.Equals(EmptySha1, StringComparison.OrdinalIgnoreCase))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            AddExpected(expected, sha, entry with { Sha1 = sha }, false);
    }
}
