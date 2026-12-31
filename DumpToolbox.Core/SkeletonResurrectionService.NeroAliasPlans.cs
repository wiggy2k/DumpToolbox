using System.Globalization;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal static IReadOnlyList<Dictionary<string, SkeletonSourceMatch>> BuildNeroAliasPlans(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            !TryReadPrimaryVolumeDescriptorIdentity(inspection, inspection.SkeletonPath, out _, out var app, out _, token) ||
            !app.Contains("NERO", StringComparison.OrdinalIgnoreCase)) return [];
        var files = Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories).Select(p => new FileInfo(p)).ToArray();
        var relative = files.ToDictionary(f => f.FullName, f => NormalizeDicRelativePath(Path.GetRelativePath(sourceDirectory, f.FullName)), GetPathComparer());
        var parents = BuildDicProvenParentMap(matches.Values, relative);
        var plans = new List<Dictionary<string, SkeletonSourceMatch>>();
        var extentPlan = BuildNeroTargetExtentAliasPlan(inspection, matches, sourceDirectory, files, relative, parents, token);
        if (extentPlan is not null) plans.Add(extentPlan);
        var entries = inspection.Entries.Where(e => e.CanRestore && !e.IsSpecial && e.DataLength > 0 &&
            !e.ContainsMode2Form2 && (e.IsoFileFlags & 0x84) == 0 && e.Extents is not { Count: > 1 }).ToArray();
        foreach (var nri in matches.Values.Where(m => m.Entry.SpecialKind == SkeletonSpecialKind.NeroProject && File.Exists(m.SourcePath)))
        {
            token.ThrowIfCancellationRequested();
            if (new FileInfo(nri.SourcePath).Length != nri.Entry.DataLength || nri.Entry.DataLength > 128 * 1024 * 1024) continue;
            var references = NeroNriFileMap.Read(File.ReadAllBytes(nri.SourcePath), nri.Entry.IsoRecordExtentLba ?? nri.Entry.ExtentLba);
            var proposed = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase); int anchors = 0;
            foreach (var entry in entries)
            {
                var names = references.Where(r => r.ExtentLba == (entry.IsoRecordExtentLba ?? entry.ExtentLba) && r.Length == entry.DataLength)
                    .Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (names.Length != 1 || !parents.TryGetValue(GetDicParentPath(NormalizeDicRelativePath(entry.IsoOriginalPath ?? entry.Path)), out var parent)) continue;
                var candidates = files.Where(f => f.Length == entry.DataLength && DiscExtractionHostNames.Decode(f.Name).Equals(names[0], StringComparison.OrdinalIgnoreCase) &&
                    GetDicParentPath(relative[f.FullName]).Equals(parent, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (candidates.Length != 1) continue;
                if (matches.TryGetValue(entry.Path, out var old) && PathsEqual(old.SourcePath, candidates[0].FullName)) anchors++;
                proposed[entry.Path] = new(entry, candidates[0].FullName, "", false, "Nero required NRI file-reference candidate", relative[candidates[0].FullName]);
            }
            if (anchors >= 8 && inspection.Entries.All(e => !e.CanRestore || !e.RequiresSource || e.IsEmpty || proposed.ContainsKey(e.Path))) plans.Add(proposed);
        }
        static (string Stem, string Ext) Project(string name)
        {
            string Clean(string s) => new(s.ToUpperInvariant().Select(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' ? c : '_').ToArray());
            return (Clean(Path.GetFileNameWithoutExtension(name))[..Math.Min(8, Path.GetFileNameWithoutExtension(name).Length)],
                Clean(Path.GetExtension(name).TrimStart('.'))[..Math.Min(3, Path.GetExtension(name).TrimStart('.').Length)]);
        }
        foreach (var ordering in new[] { StringComparer.OrdinalIgnoreCase, StringComparer.Ordinal })
        {
            var orderedPlan = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            foreach (var parent in parents)
            {
                var targets = entries.Where(e => GetDicParentPath(NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path))
                    .Equals(parent.Key, StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.IsoRecordExtentLba ?? e.ExtentLba).ToArray();
                var sources = files.Where(f => f.Length > 0 && GetDicParentPath(relative[f.FullName])
                    .Equals(parent.Value, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Name, ordering).ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
                if (targets.Length < 8 || targets.Length != sources.Length ||
                    targets.Select((e, n) => e.DataLength == sources[n].Length).Any(equal => !equal)) continue;
                int anchors = 0, provenOrderAnchors = 0; bool conflict = false;
                for (int n = 0; n < targets.Length; n++)
                {
                    if (!matches.TryGetValue(targets[n].Path, out var old)) continue;
                    if (PathsEqual(old.SourcePath, sources[n].FullName))
                    {
                        anchors++;
                        if (old.MatchMethod.StartsWith("Joliet Level-1 collision directory: source lexical rank", StringComparison.Ordinal)) provenOrderAnchors++;
                    }
                    else if (old.MatchMethod == "exact" || old.Entry.Sha1 is not null) conflict = true;
                }
                if (conflict || anchors < 8 || provenOrderAnchors < 2) continue;
                for (int n = 0; n < targets.Length; n++)
                {
                    if (matches.TryGetValue(targets[n].Path, out var old) && PathsEqual(old.SourcePath, sources[n].FullName)) continue;
                    orderedPlan[targets[n].Path] = new(targets[n], sources[n].FullName, "", false,
                        "Nero primary-name allocator candidate", relative[sources[n].FullName]); changed = true;
                }
            }
            if (changed && inspection.Entries.All(e => !e.CanRestore || !e.RequiresSource || e.IsEmpty || orderedPlan.ContainsKey(e.Path)) &&
                !plans.Any(p => p.Count == orderedPlan.Count && p.All(pair => orderedPlan.TryGetValue(pair.Key, out var other) && PathsEqual(pair.Value.SourcePath, other.SourcePath)))) plans.Add(orderedPlan);
        }
        foreach (var ordering in new[] { StringComparer.OrdinalIgnoreCase, StringComparer.Ordinal })
        {
            var proposals = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase);
            bool conflict = false; int collisionFamilies = 0;
            foreach (var parent in parents)
            {
                token.ThrowIfCancellationRequested();
                var targets = entries.Where(e => GetDicParentPath(NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path)).Equals(parent.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
                foreach (var family in files.Where(f => GetDicParentPath(relative[f.FullName]).Equals(parent.Value, StringComparison.OrdinalIgnoreCase) && f.Name.All(c => c < 128)).GroupBy(f => Project(f.Name)))
                {
                    if (family.Key.Stem.Length == 0 || family.Count() > 128) continue;
                    if (family.Count() > 1 && family.Key.Stem.Length != 8) continue;
                    var ordered = family.OrderBy(f => f.Name, ordering).ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
                    var pairs = new List<(SkeletonContentEntry Entry, FileInfo File)>(); bool valid = true;
                    for (int n = 0; n < ordered.Length; n++)
                    {
                        string suffix = n == 0 ? "" : (n + 1).ToString(CultureInfo.InvariantCulture);
                        if (suffix.Length >= family.Key.Stem.Length) { valid = false; break; }
                        string stem = n == 0 ? family.Key.Stem : family.Key.Stem[..(8 - suffix.Length)] + suffix;
                        string leaf = stem + (family.Key.Ext.Length == 0 ? "" : "." + family.Key.Ext);
                        var found = targets.Where(e => GetDicFilename(e.IsoOriginalPath ?? e.Path).Equals(leaf, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (found.Length != 1 || found[0].DataLength != ordered[n].Length) { valid = false; break; }
                        if (matches.TryGetValue(found[0].Path, out var existing) &&
                            (existing.MatchMethod == "exact" || existing.Entry.Sha1 is not null ||
                             ordered.Count(f => f.Length == found[0].DataLength) == 1) &&
                            !PathsEqual(existing.SourcePath, ordered[n].FullName)) { valid = false; break; }
                        pairs.Add((found[0], ordered[n]));
                    }
                    if (!valid) continue;
                    if (ordered.Length > 1) collisionFamilies++;
                    foreach (var pair in pairs)
                    {
                        var proposed = new SkeletonSourceMatch(pair.Entry, pair.File.FullName, "", false, "Nero primary-name allocator candidate", relative[pair.File.FullName]);
                        if (proposals.TryGetValue(pair.Entry.Path, out var prior) && !PathsEqual(prior.SourcePath, proposed.SourcePath)) conflict = true;
                        proposals[pair.Entry.Path] = proposed;
                    }
                }
            }
            if (conflict || collisionFamilies == 0 || proposals.Values.GroupBy(p => p.SourcePath, GetPathComparer()).Any(g => g.Count() > 1)) continue;
            if (matches.Values.Any(m => !proposals.ContainsKey(m.Entry.Path) && proposals.Values.Any(p => PathsEqual(p.SourcePath, m.SourcePath)))) continue;
            var candidate = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in proposals) candidate[pair.Key] = pair.Value;
            if (inspection.Entries.Any(e => e.CanRestore && e.RequiresSource && !e.IsEmpty && !candidate.ContainsKey(e.Path))) continue;
            if (candidate.All(p => matches.TryGetValue(p.Key, out var prior) && PathsEqual(prior.SourcePath, p.Value.SourcePath))) continue;
            if (!plans.Any(p => p.Count == candidate.Count && p.All(pair => candidate.TryGetValue(pair.Key, out var other) && PathsEqual(pair.Value.SourcePath, other.SourcePath)))) plans.Add(candidate);
        }
        return plans;
    }
}
