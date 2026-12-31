using System.Globalization;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal const string NeroTargetExtentAliasCandidate = "Nero target-extent collision-order candidate";

    /// <summary>
    /// Checks allocation against TARGET file extents. Source enumeration order and
    /// donor-image LBAs are deliberately not inputs. An unknown payload identity is
    /// resolved only by an independent match or a unique residual length; otherwise
    /// the existing allocator candidates remain available to the hash-gated caller.
    /// </summary>
    internal static Dictionary<string, SkeletonSourceMatch>? BuildNeroTargetExtentAliasPlan(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, FileInfo[] files, IReadOnlyDictionary<string, string> relative,
        IReadOnlyDictionary<string, string> parents, CancellationToken token)
    {
        string Primary(SkeletonContentEntry e) => NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path);
        var entries = inspection.Entries.Where(e => !e.IsSpecial && e.CanRestore &&
            !e.ContainsMode2Form2 && (e.IsoFileFlags & 0x86) == 0 &&
            e.Extents is not { Count: > 1 }).ToArray();
        var plan = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
        var sourceDirectories = Directory.GetDirectories(sourceDirectory, "*", SearchOption.AllDirectories)
            .Select(p => NormalizeDicRelativePath(Path.GetRelativePath(sourceDirectory, p))).ToArray();
        bool changed = false;
        foreach (var parent in parents)
        {
            token.ThrowIfCancellationRequested();
            var siblings = entries.Where(e => GetDicParentPath(Primary(e)).Equals(parent.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var sourceSiblings = files.Where(f => relative.TryGetValue(f.FullName, out var path) &&
                GetDicParentPath(path).Equals(parent.Value, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var group in sourceSiblings.GroupBy(f => NeroOrdinaryAlias(GetDicFilename(relative[f.FullName]), false), StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (group.Key is null || group.Count() < 2) continue;
                // Mixed file/directory collisions have not been validated. Include
                // empty directories in this check rather than silently dropping them.
                if (sourceDirectories.Any(p => GetDicParentPath(p).Equals(parent.Value, StringComparison.OrdinalIgnoreCase) &&
                    NeroOrdinaryAlias(GetDicFilename(p), true) == group.Key)) continue;
                var sources = group.ToArray();
                // An empty file consumes a name but supplies no dependable data-order
                // position. Do not remove it and silently renumber the other members.
                if (sources.Any(f => f.Length == 0)) continue;
                var aliases = Enumerable.Range(1, sources.Length).Select(rank => NeroNumberedAlias(group.Key, rank, false)).ToHashSet(StringComparer.Ordinal);
                var targets = siblings.Where(e => aliases.Contains(StripIsoVersionForMatching(GetDicFilename(Primary(e))).ToUpperInvariant())).ToArray();
                if (targets.Length != sources.Length || targets.Any(e => e.DataLength <= 0)) continue;
                if (!TryOrderNeroCollisionTargets(group.Key, false, targets.Select(e =>
                    new NeroCollisionTarget(GetDicFilename(Primary(e)), e.IsoRecordExtentLba ?? e.ExtentLba)).ToArray(), out _)) continue;

                var assignments = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
                var remaining = sources.ToList();
                // Existing independently identified payloads are authoritative. A
                // previous lexical-rank guess must not become its own anchor.
                foreach (var target in targets)
                {
                    if (!matches.TryGetValue(target.Path, out var match) || !NeroIndependentMatch(match)) continue;
                    var source = remaining.SingleOrDefault(f => PathsEqual(f.FullName, match.SourcePath));
                    if (source is null || source.Length != target.DataLength) { assignments.Clear(); break; }
                    assignments[target.Path] = source; remaining.Remove(source);
                }
                if (targets.Any(t => matches.TryGetValue(t.Path, out var m) && NeroIndependentMatch(m) && !assignments.ContainsKey(t.Path))) continue;
                bool advanced;
                do
                {
                    advanced = false;
                    foreach (var target in targets.Where(t => !assignments.ContainsKey(t.Path)))
                    {
                        var candidates = remaining.Where(f => f.Length == target.DataLength).ToArray();
                        // Reverse uniqueness matters too: two equal-sized targets
                        // cannot both claim the sole source of that length.
                        if (candidates.Length != 1 || targets.Count(t => !assignments.ContainsKey(t.Path) && t.DataLength == target.DataLength) != 1) continue;
                        assignments[target.Path] = candidates[0]; remaining.Remove(candidates[0]); advanced = true;
                    }
                } while (advanced);
                if (assignments.Count != targets.Length) continue;
                var targetPaths = targets.Select(t => t.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (plan.Values.Any(m => !targetPaths.Contains(m.Entry.Path) && assignments.Values.Any(f => PathsEqual(f.FullName, m.SourcePath)))) continue;
                foreach (var target in targets)
                {
                    var source = assignments[target.Path];
                    if (matches.TryGetValue(target.Path, out var old) && PathsEqual(old.SourcePath, source.FullName) && NeroIndependentMatch(old)) continue;
                    plan[target.Path] = new(target, source.FullName, "", false, NeroTargetExtentAliasCandidate, relative[source.FullName]);
                    changed = true;
                }
            }
        }
        if (!changed || inspection.Entries.Any(e => e.CanRestore && e.RequiresSource && !e.IsEmpty && !plan.ContainsKey(e.Path))) return null;
        if (plan.Values.GroupBy(m => m.SourcePath, GetPathComparer()).Any(g => g.Select(m => m.Entry.ExtentLba).Distinct().Count() > 1)) return null;
        // Directory aliases use the first FILE in each target subtree, never the
        // directory record's own LBA. Incomplete/empty groups cannot select an order.
        if (!NeroDirectoryOrdersAgree(inspection, plan, sourceDirectories, relative, token)) return null;
        return plan;
    }

    private static bool NeroIndependentMatch(SkeletonSourceMatch match)
        => match.MatchMethod == "exact" || match.MatchMethod == "DIC whole-image hash-verified ambiguous source" ||
           !string.IsNullOrWhiteSpace(match.Entry.Sha1) && match.Entry.Sha1.Equals(match.Sha1, StringComparison.OrdinalIgnoreCase);

    private static bool NeroDirectoryOrdersAgree(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> plan, string[] sourceDirectories,
        IReadOnlyDictionary<string, string> relative, CancellationToken token)
    {
        var parents = BuildDicProvenParentMap(plan.Values, relative);
        var reverse = parents.GroupBy(p => p.Value, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Key, StringComparer.OrdinalIgnoreCase);
        foreach (var parent in sourceDirectories.GroupBy(GetDicParentPath, StringComparer.OrdinalIgnoreCase))
        foreach (var family in parent.GroupBy(p => NeroOrdinaryAlias(GetDicFilename(p), true), StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (family.Key is null || family.Count() < 2) continue;
            if (family.Any(p => !reverse.ContainsKey(p)) ||
                family.Select(p => GetDicParentPath(reverse[p])).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) return false;
            var targets = family.Select(p => new NeroCollisionTarget(GetDicFilename(reverse[p]),
                FirstNeroTargetFileLba(inspection.Entries, reverse[p]))).ToArray();
            if (!TryOrderNeroCollisionTargets(family.Key, true, targets, out _)) return false;
        }
        return true;
    }

    internal sealed record NeroCollisionTarget(string Alias, long? FirstFileLba);

    internal static long? FirstNeroTargetFileLba(IEnumerable<SkeletonContentEntry> entries, string directory)
    {
        string prefix = NormalizeDicRelativePath(directory).TrimEnd('/') + "/";
        var descendants = entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 0x02) == 0 && e.DataLength > 0 &&
            NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (descendants.Any(e => !e.CanRestore || e.ContainsMode2Form2 || (e.IsoFileFlags & 0x84) != 0 || e.Extents is { Count: > 1 })) return null;
        return descendants.Length == 0 ? null : descendants.Min(e => (long)(e.IsoRecordExtentLba ?? e.ExtentLba));
    }

    internal static bool TryOrderNeroCollisionTargets(string ordinaryAlias, bool directory,
        IReadOnlyList<NeroCollisionTarget> targets, out IReadOnlyList<NeroCollisionTarget> ordered)
    {
        ordered = [];
        int dot = directory ? -1 : ordinaryAlias.LastIndexOf('.');
        string stem = dot > 0 ? ordinaryAlias[..dot] : ordinaryAlias;
        if (stem.Length != 8 || targets.Count < 2 || targets.Any(t => t.FirstFileLba is null or <= 0) ||
            targets.Select(t => t.FirstFileLba).Distinct().Count() != targets.Count ||
            targets.Select(t => t.Alias).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Count) return false;
        var ranked = targets.OrderBy(t => t.FirstFileLba).ToArray();
        for (int n = 0; n < ranked.Length; n++)
            if (!StripIsoVersionForMatching(ranked[n].Alias).Equals(NeroNumberedAlias(ordinaryAlias, n + 1, directory), StringComparison.OrdinalIgnoreCase)) return false;
        ordered = ranked;
        return true;
    }

    private static string? NeroOrdinaryAlias(string source, bool directory)
    {
        string decoded = DiscExtractionHostNames.Decode(source);
        return decoded.Any(c => c >= 128) ? null : JolietNameProjection.ToIsoLevel1(decoded, !directory);
    }

    private static string NeroNumberedAlias(string ordinaryAlias, int rank, bool directory)
    {
        if (rank == 1) return ordinaryAlias;
        int dot = directory ? -1 : ordinaryAlias.LastIndexOf('.');
        string stem = dot > 0 ? ordinaryAlias[..dot] : ordinaryAlias;
        string extension = dot > 0 ? ordinaryAlias[dot..] : "";
        string suffix = rank.ToString(CultureInfo.InvariantCulture);
        return stem[..Math.Max(0, Math.Min(stem.Length, 8 - suffix.Length))] + suffix + extension;
    }
}
