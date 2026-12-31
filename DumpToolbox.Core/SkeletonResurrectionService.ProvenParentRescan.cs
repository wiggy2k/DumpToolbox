using DumpToolbox.Core.Mastering;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal const string ProvenParentLiteralMatchMethod = "DIC-proven parent + exact literal filename and size";
    internal const string ClosedLiteralAliasMatchMethod = "DIC-proven parent + closed literal/tilde filename pair and size";
    internal const string CompleteTruncatedLiteralMatchMethod = "DIC-proven parent + complete literal 8.3 truncation tree and size";

    internal static bool IsIndependentDicBracketAnchor(SkeletonSourceMatch match)
        => match.SourceRelativePath is not null && match.MatchMethod is
            "exact" or "ISO9660 exact relative path+filename+size" or
            "DIC whole-image hash-verified ambiguous source" or
            ProvenParentLiteralMatchMethod or ClosedLiteralAliasMatchMethod or CompleteTruncatedLiteralMatchMethod;

    internal static IReadOnlyList<SkeletonSourceMatch> MatchProvenParentTimestampFiles(
        SkeletonInspectionResult inspection, Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, IReadOnlyDictionary<string, string> provenParents,
        CancellationToken token)
    {
        var added = new List<SkeletonSourceMatch>();
        var entries = inspection.Entries.Where(e => e.CanRestore && e.RequiresSource && !e.IsEmpty &&
            (e.IsoFileFlags & 4) == 0 && e.RecordingTime is not null).ToArray();
        string Parent(SkeletonContentEntry entry) => GetDicParentPath(NormalizeDicRelativePath(entry.IsoOriginalPath ?? entry.Path));
        bool Available(FileInfo source, SkeletonContentEntry entry) => !matches.Values.Any(match =>
            GetPathComparer().Equals(match.SourcePath, source.FullName) && match.Entry.ExtentLba != entry.ExtentLba);
        foreach (var entry in entries.Where(entry => !matches.ContainsKey(entry.Path)))
        {
            token.ThrowIfCancellationRequested();
            string parent = Parent(entry);
            if (!provenParents.TryGetValue(parent, out string? sourceParent)) continue;
            // Intrinsic candidate counts include claimed sources and assigned records.
            // A weaker sibling choice cannot manufacture a reciprocal singleton.
            var intrinsic = files.Where(file => file.Length == entry.DataLength &&
                relativePaths.TryGetValue(file.FullName, out var relative) &&
                GetDicParentPath(relative).Equals(sourceParent, StringComparison.OrdinalIgnoreCase) &&
                SourceTimestampMatchesDicRecordingTime(file, entry.RecordingTime!.Value)).ToArray();
            bool strict = intrinsic.Length != 1;
            if (strict)
            {
                if (!TryGetTildeAliasInfo(entry, out _, out string family, out _, out string extension)) continue;
                intrinsic = intrinsic.Where(file => SourceMatchesAliasFamily(file.Name, family, extension)).ToArray();
            }
            if (intrinsic.Length != 1 || !Available(intrinsic[0], entry)) continue;
            FileInfo selected = intrinsic[0];
            var reverse = entries.Where(other => other.DataLength == selected.Length &&
                Parent(other).Equals(parent, StringComparison.OrdinalIgnoreCase) &&
                SourceTimestampMatchesDicRecordingTime(selected, other.RecordingTime!.Value) &&
                (!strict || TryGetTildeAliasInfo(other, out _, out string family, out _, out string extension) &&
                    SourceMatchesAliasFamily(selected.Name, family, extension)))
                .Select(other => other.ExtentLba).Distinct().ToArray();
            if (reverse.Length != 1) continue;
            var match = new SkeletonSourceMatch(entry, selected.FullName, "", false, strict
                ? "DICSimulator PROVEN_PARENT_STRICT_ALIAS_SIZE_TIMESTAMP"
                : "DICSimulator PROVEN_PARENT_RESCAN_SIZE_TIMESTAMP", relativePaths[selected.FullName]);
            matches[entry.Path] = match; added.Add(match);
        }
        return added;
    }

    internal static void MatchCompleteTruncatedLiteralParents(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, IReadOnlyDictionary<string, string> parents)
    {
        RepairEquivalentLiteralCycles(inspection, matches, files, relativePaths, parents);
        string Primary(SkeletonContentEntry e) => NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path);
        foreach (var parent in parents)
        {
            var entries = inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 4) == 0 &&
                GetDicParentPath(Primary(e)).Equals(parent.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var sources = files.Where(f => relativePaths.TryGetValue(f.FullName, out var path) &&
                GetDicParentPath(path).Equals(parent.Value, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (entries.Length < 2 || entries.Length != sources.Length || entries.Any(e => GetDicFilename(Primary(e)).Contains('~'))) continue;
            bool Projects(FileInfo file, SkeletonContentEntry entry)
            {
                string target = GetDicFilename(Primary(entry));
                if (file.Name.Equals(target, StringComparison.OrdinalIgnoreCase)) return true;
                if (file.Name.Any(ch => ch > 127)) return false;
                string stem = Path.GetFileNameWithoutExtension(file.Name), extension = Path.GetExtension(file.Name);
                return stem.Length > 8 && Path.GetFileNameWithoutExtension(target).Length == 8 &&
                    (stem[..8] + extension[..Math.Min(extension.Length, 4)]).Equals(target, StringComparison.OrdinalIgnoreCase);
            }
            var proposals = entries.Select(entry => (Entry: entry, Sources: sources.Where(f => f.Length == entry.DataLength && Projects(f, entry)).ToArray())).ToArray();
            if (proposals.Any(p => p.Sources.Length != 1) || proposals.Select(p => p.Sources[0].FullName).Distinct(GetPathComparer()).Count() != sources.Length) continue;
            var paths = entries.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (matches.Values.Any(m => !paths.Contains(m.Entry.Path) && sources.Any(f => GetPathComparer().Equals(f.FullName, Path.GetFullPath(m.SourcePath))))) continue;
            foreach (var p in proposals)
                if (!matches.ContainsKey(p.Entry.Path)) matches[p.Entry.Path] = new(p.Entry, p.Sources[0].FullName, "", false,
                    CompleteTruncatedLiteralMatchMethod, relativePaths[p.Sources[0].FullName]);
        }
    }

    internal static void RepairEquivalentLiteralCycles(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, IReadOnlyDictionary<string, string> parents)
    {
        // Claims change as cycles are repaired, but checking every source's existence
        // again for every parent causes hundreds of thousands of SMB round trips.
        // Cache only within this matching pass; payload reads still validate access.
        var sourceExists = new Dictionary<string, bool>(GetPathComparer());
        bool Exists(string path)
        {
            if (!sourceExists.TryGetValue(path, out bool exists))
                sourceExists[path] = exists = File.Exists(path);
            return exists;
        }
        foreach (var parent in parents)
        {
            var entries = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0 && (e.IsoFileFlags & 0x84) == 0 &&
                GetDicParentPath(NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path)).Equals(parent.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var sources = files.Where(f => relativePaths.TryGetValue(f.FullName, out var path) &&
                GetDicParentPath(path).Equals(parent.Value, StringComparison.OrdinalIgnoreCase)).ToArray();
            var exact = entries.Select(e => (Entry: e, Files: sources.Where(f => f.Length == e.DataLength &&
                    !GetDicFilename(e.IsoOriginalPath ?? e.Path).Contains('~') &&
                    f.Name.Equals(GetDicFilename(e.IsoOriginalPath ?? e.Path), StringComparison.OrdinalIgnoreCase)).ToArray()))
                .Where(p => p.Files.Length == 1).ToDictionary(p => p.Entry.Path, p => p.Files[0], StringComparer.OrdinalIgnoreCase);
            var claims = matches.Values.Where(m => !m.IsXa && m.SourceImageLba is null && Exists(m.SourcePath))
                .GroupBy(m => Path.GetFullPath(m.SourcePath), GetPathComparer())
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Entry.Path, GetPathComparer());
            var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var start in exact.Keys)
            {
                if (done.Contains(start)) continue;
                var cycle = new List<string>(); string current = start;
                while (cycle.Count < 16 && exact.TryGetValue(current, out var wanted) &&
                    matches.TryGetValue(current, out var existing) && !existing.IsXa && existing.SourceImageLba is null &&
                    claims.TryGetValue(wanted.FullName, out var next))
                {
                    cycle.Add(current); current = next;
                    if (current.Equals(start, StringComparison.OrdinalIgnoreCase)) break;
                    if (cycle.Contains(current, StringComparer.OrdinalIgnoreCase)) break;
                }
                if (cycle.Count < 2 || !current.Equals(start, StringComparison.OrdinalIgnoreCase) ||
                    cycle.Any(path => new FileInfo(matches[path].SourcePath).Length != exact[path].Length ||
                        !DicSourceFilesHaveIdenticalPayloads(matches[path].SourcePath, exact[path].FullName, default))) continue;
                foreach (string path in cycle)
                {
                    var wanted = exact[path]; matches[path] = matches[path] with
                    {
                        SourcePath = wanted.FullName, SourceRelativePath = relativePaths[wanted.FullName],
                        MatchMethod = ProvenParentLiteralMatchMethod
                    };
                    done.Add(path);
                }
            }
        }
    }

    internal static void MatchClosedLiteralAliasPairs(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, IReadOnlyDictionary<string, string> parents)
    {
        string Primary(SkeletonContentEntry e) => NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path);
        var entries = inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 4) == 0 && e.DataLength > 0).ToArray();
        foreach (var parent in parents)
        {
            var targets = entries.Where(e => GetDicParentPath(Primary(e)).Equals(parent.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var siblings = files.Where(f => relativePaths.TryGetValue(f.FullName, out var path) &&
                GetDicParentPath(path).Equals(parent.Value, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var literal in targets.Where(e => !GetDicFilename(Primary(e)).Contains('~')))
            {
                string leaf = GetDicFilename(Primary(literal)), extension = Path.GetExtension(leaf), stem = Path.GetFileNameWithoutExtension(leaf);
                var aliases = targets.Select(e => (Entry: e, Alias: Regex.Match(GetDicFilename(Primary(e)), @"^(?<prefix>[\p{L}\p{Nd}_]{1,6})~1\.(?<ext>[^.]+)$")))
                    .Where(p => p.Alias.Success && extension.Equals("." + p.Alias.Groups["ext"].Value, StringComparison.OrdinalIgnoreCase) &&
                        stem.StartsWith(p.Alias.Groups["prefix"].Value, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (aliases.Length != 1) continue;
                var alias = aliases[0]; string prefix = alias.Alias.Groups["prefix"].Value;
                if (literal.Sha1 is not null || alias.Entry.Sha1 is not null) continue;
                if (targets.Count(e => JolietSourceBelongsToNumericShortAliasFamily(GetDicFilename(Primary(e)), prefix, extension.TrimStart('.'))) != 2) continue;
                var related = siblings.Where(f => JolietSourceBelongsToNumericShortAliasFamily(f.Name, prefix, extension.TrimStart('.'))).ToArray();
                var exact = related.Where(f => f.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (related.Length != 2 || exact.Length != 1) continue;
                var shortened = related.Single(f => !GetPathComparer().Equals(f.FullName, exact[0].FullName));
                if (Path.GetFileNameWithoutExtension(shortened.Name).Length <= 8 || exact[0].Length != literal.DataLength || shortened.Length != alias.Entry.DataLength ||
                    (literal.RecordingTime is DateTimeOffset own && !SourceTimestampMatchesDicRecordingTime(exact[0], own)) ||
                    (alias.Entry.RecordingTime is DateTimeOffset other && !SourceTimestampMatchesDicRecordingTime(shortened, other))) continue;
                if (matches.Values.Any(m => m.Entry.Path != literal.Path && m.Entry.Path != alias.Entry.Path &&
                    related.Any(f => GetPathComparer().Equals(f.FullName, Path.GetFullPath(m.SourcePath))))) continue;
                matches[literal.Path] = new(literal, exact[0].FullName, "", false, ClosedLiteralAliasMatchMethod, relativePaths[exact[0].FullName]);
                matches[alias.Entry.Path] = new(alias.Entry, shortened.FullName, "", false, ClosedLiteralAliasMatchMethod, relativePaths[shortened.FullName]);
            }
        }
    }

    internal static Dictionary<string, string> BuildDicProvenParentMap(
        IEnumerable<SkeletonSourceMatch> matches, IReadOnlyDictionary<string, string> relativePaths)
    {
        var observations = new List<(string Target, string Source)>();
        foreach (var match in matches.Where(m => m.Entry.SpecialKind == SkeletonSpecialKind.None && (m.Entry.IsoFileFlags & 4) == 0))
        {
            string? relative = match.SourceRelativePath;
            if (string.IsNullOrWhiteSpace(relative)) relativePaths.TryGetValue(match.SourcePath, out relative);
            if (string.IsNullOrWhiteSpace(relative)) continue;
            string target = GetDicParentPath(NormalizeDicRelativePath(match.Entry.IsoOriginalPath ?? match.Entry.Path));
            string source = GetDicParentPath(NormalizeDicRelativePath(relative));
            observations.Add((target, source));
            string[] targetParts = target.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string[] sourceParts = source.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // A child proves corresponding ancestors only when tree depths agree.
            if (targetParts.Length != sourceParts.Length) continue;
            for (int depth = 1; depth < targetParts.Length; depth++)
                observations.Add((string.Join('/', targetParts.Take(depth)), string.Join('/', sourceParts.Take(depth))));
        }
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in observations.GroupBy(p => p.Target, StringComparer.OrdinalIgnoreCase))
        {
            string[] sources = group.Select(p => p.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (sources.Length != 1) continue;
            if (observations.Where(p => p.Source.Equals(sources[0], StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) continue;
            result[group.Key] = sources[0];
        }
        return result;
    }

    internal static IReadOnlyList<SkeletonSourceMatch> MatchProvenParentLiteralFiles(
        SkeletonInspectionResult inspection, Dictionary<string, SkeletonSourceMatch> matches,
        FileInfo[] files, IReadOnlyDictionary<string, string> relativePaths,
        IReadOnlyDictionary<string, string> provenParents, JolietNamingProfile? profile, CancellationToken token)
    {
        var added = new List<SkeletonSourceMatch>();
        var entries = inspection.Entries.Where(e => e.SpecialKind == SkeletonSpecialKind.None && (e.IsoFileFlags & 4) == 0).ToArray();
        string Primary(SkeletonContentEntry e) => NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path);
        var sourceParents = relativePaths.Values.Select(GetDicParentPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string? ResolveParent(string parent)
        {
            foreach (var prefix in provenParents.Keys.OrderByDescending(p => p.Length))
            {
                if (prefix.Length > 0 && !parent.Equals(prefix, StringComparison.OrdinalIgnoreCase) &&
                    !parent.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) continue;
                string suffix = parent[prefix.Length..].TrimStart('/');
                string basis = provenParents[prefix];
                string candidate = suffix.Length == 0 ? basis : basis.Length == 0 ? suffix : basis + "/" + suffix;
                // Descendants must retain every directory component literally.
                string[] found = sourceParents.Where(p => p.Equals(candidate, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (found.Length == 1 && found[0].Split('/', StringSplitOptions.RemoveEmptyEntries).Length ==
                    parent.Split('/', StringSplitOptions.RemoveEmptyEntries).Length) return found[0];
            }
            return null;
        }
        var resolved = entries.Select(e => GetDicParentPath(Primary(e))).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => (Target: p, Source: ResolveParent(p))).Where(p => p.Source is not null).ToArray();
        var parentMap = resolved.Where(p => resolved.Count(other => other.Source!.Equals(p.Source, StringComparison.OrdinalIgnoreCase)) == 1)
            .ToDictionary(p => p.Target, p => p.Source!, StringComparer.OrdinalIgnoreCase);
        var completeLiteralParents = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool CompleteLiteralParent(string targetParent, FileInfo[] siblings)
        {
            if (completeLiteralParents.TryGetValue(targetParent, out bool complete)) return complete;
            var targets = entries.Where(e => GetDicParentPath(Primary(e)).Equals(targetParent, StringComparison.OrdinalIgnoreCase)).ToArray();
            complete = targets.Length == siblings.Length && targets.Length > 0 &&
                targets.All(e => siblings.Count(f => f.Length == e.DataLength &&
                    f.Name.Equals(GetDicFilename(Primary(e)), StringComparison.OrdinalIgnoreCase)) == 1) &&
                siblings.All(f => targets.Count(e => e.DataLength == f.Length &&
                    GetDicFilename(Primary(e)).Equals(f.Name, StringComparison.OrdinalIgnoreCase)) == 1);
            completeLiteralParents[targetParent] = complete;
            return complete;
        }
        var completeLiteralFamilies = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool ClosedLiteralAndDosAliasFamily(string targetParent, string leaf, FileInfo[] siblings)
        {
            var aliases = entries.Where(e => GetDicParentPath(Primary(e)).Equals(targetParent, StringComparison.OrdinalIgnoreCase))
                .Select(e => (Entry: e, Alias: Regex.Match(GetDicFilename(Primary(e)), @"^(?<prefix>[\p{L}\p{Nd}_]{1,6})~[1-9]\d*\.(?<ext>[^.]+)$")))
                .Where(p => p.Alias.Success && Path.GetExtension(leaf).Equals("." + p.Alias.Groups["ext"].Value, StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileNameWithoutExtension(leaf).StartsWith(p.Alias.Groups["prefix"].Value, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (aliases.Length == 0) return false;
            var sources = siblings.Where(f => f.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase) ||
                aliases.Any(a => JolietSourceBelongsToNumericShortAliasFamily(f.Name, a.Alias.Groups["prefix"].Value,
                    a.Alias.Groups["ext"].Value))).ToArray();
            // A complete DOS-style family reserves its one legal literal 8.3 name;
            // every other source must require shortening and fit a tilde record.
            return sources.Length == aliases.Length + 1 && sources.Count(f => f.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase)) == 1 &&
                sources.Where(f => !f.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase)).All(f =>
                    Path.GetFileNameWithoutExtension(f.Name).Length > 8 && aliases.Any(a => a.Entry.DataLength == f.Length &&
                        JolietSourceBelongsToNumericShortAliasFamily(f.Name, a.Alias.Groups["prefix"].Value, a.Alias.Groups["ext"].Value)));
        }
        bool CompleteLiteralFamily(string targetParent, string leaf, FileInfo[] siblings)
        {
            // Numbered and trailing-underscore aliases can also be literal names.
            // Resolve either member only when the entire colliding family retains
            // a one-to-one literal mapping; an extra related source blocks it.
            var numbered = Regex.Match(Path.GetFileNameWithoutExtension(leaf), @"^(?<stem>.+?)(?:_[1-9]\d*|_+)$", RegexOptions.CultureInvariant);
            string stem = numbered.Success ? numbered.Groups["stem"].Value : Path.GetFileNameWithoutExtension(leaf);
            string extension = Path.GetExtension(leaf);
            string key = targetParent + "/" + stem + extension;
            if (completeLiteralFamilies.TryGetValue(key, out bool complete)) return complete;
            bool Related(string name) => Path.GetExtension(name).Equals(extension, StringComparison.OrdinalIgnoreCase) &&
                (Path.GetFileNameWithoutExtension(name).Equals(stem, StringComparison.OrdinalIgnoreCase) ||
                 Path.GetFileNameWithoutExtension(name).StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase) ||
                 JolietPathProjectsToIsoPath(name, leaf, profile, true, false));
            var targets = entries.Where(e => GetDicParentPath(Primary(e)).Equals(targetParent, StringComparison.OrdinalIgnoreCase) &&
                Related(GetDicFilename(Primary(e)))).ToArray();
            var sources = siblings.Where(file => Related(file.Name)).ToArray();
            complete = targets.Length >= 2 && targets.Length == sources.Length &&
                targets.All(e => sources.Count(file => file.Length == e.DataLength &&
                    file.Name.Equals(GetDicFilename(Primary(e)), StringComparison.OrdinalIgnoreCase)) == 1) &&
                sources.All(file => targets.Count(e => file.Length == e.DataLength &&
                    GetDicFilename(Primary(e)).Equals(file.Name, StringComparison.OrdinalIgnoreCase)) == 1);
            completeLiteralFamilies[key] = complete; return complete;
        }
        foreach (var entry in entries.Where(e => e.CanRestore && e.RequiresSource && e.DataLength > 0 && !matches.ContainsKey(e.Path)))
        {
            token.ThrowIfCancellationRequested();
            string primary = Primary(entry), parent = GetDicParentPath(primary), leaf = GetDicFilename(primary);
            if (leaf.Contains('~') || !parentMap.TryGetValue(parent, out string? sourceParent)) continue;
            var siblings = files.Where(f => relativePaths.TryGetValue(f.FullName, out string? relative) &&
                GetDicParentPath(relative).Equals(sourceParent, StringComparison.OrdinalIgnoreCase)).ToArray();
            var literal = siblings.Where(f => f.Length == entry.DataLength && f.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (literal.Length != 1) continue;
            var selected = literal[0];
            if (entry.RecordingTime is DateTimeOffset time && !SourceTimestampMatchesDicRecordingTime(selected, time)) continue;
            if (matches.Values.Any(m => GetPathComparer().Equals(Path.GetFullPath(m.SourcePath), Path.GetFullPath(selected.FullName)) &&
                m.Entry.ExtentLba != entry.ExtentLba)) continue;
            if (entries.Count(e => e.DataLength == entry.DataLength && GetDicParentPath(Primary(e)).Equals(parent, StringComparison.OrdinalIgnoreCase) &&
                GetDicFilename(Primary(e)).Equals(leaf, StringComparison.OrdinalIgnoreCase)) != 1) continue;
            bool competingProjection = siblings.Any(f => f.Length == entry.DataLength && !GetPathComparer().Equals(f.FullName, selected.FullName) &&
                JolietPathProjectsToIsoPath(f.Name, leaf, profile, true, false));
            // A complete one-to-one literal tree or closed family proves preservation
            // of these names. Extra colliding long names keep that family unresolved.
            if (competingProjection && !CompleteLiteralParent(parent, siblings) && !CompleteLiteralFamily(parent, leaf, siblings) &&
                !ClosedLiteralAndDosAliasFamily(parent, leaf, siblings)) continue;
            var match = new SkeletonSourceMatch(entry, selected.FullName, "", false,
                ProvenParentLiteralMatchMethod, relativePaths[selected.FullName]);
            matches[entry.Path] = match;
            added.Add(match);
        }
        return added;
    }
}
