using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
namespace DumpToolbox.Core;
public sealed partial class SkeletonResurrectionService
{
    private const string ProvenAliasRankMethod = "Same-directory exact size + DIC-proven numeric alias name rank";
    private sealed record NumericRankAlias(SkeletonContentEntry Entry, string Prefix, int Number, string Extension);
    internal static void MatchProvenNumericAliasRanks(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, IReadOnlyDictionary<string, string> parents, CancellationToken token)
    {
        IComparer<string>[] orderings = [StringComparer.Ordinal, StringComparer.OrdinalIgnoreCase,
            Comparer<string>.Create((a, b) =>
            {
                int stem = StringComparer.Ordinal.Compare(Path.GetFileNameWithoutExtension(a), Path.GetFileNameWithoutExtension(b));
                return stem != 0 ? stem : StringComparer.Ordinal.Compare(Path.GetExtension(a), Path.GetExtension(b));
            }), DumpToolbox.Core.Mastering.JolietNameComparers.CompatibilityFilenameCaseInsensitive];
        static bool IsIndependent(SkeletonSourceMatch match) => match.MatchMethod != EquivalentDicPayloadMatchMethod &&
            match.MatchMethod != "Same-directory exact size + DIC-proven ordinal Joliet extent order" &&
            match.MatchMethod != "Same-directory exact size + DIC-proven local extent/name bracket";
        var literalClaims = matches.Values.Where(match =>
                (DicLogImportService.MatchMethodTrustsRelativePath(match.MatchMethod) ||
                 match.MatchMethod == "Joliet tree path (primary-compatible spelling) + exact size") &&
                GetDicFilename(NormalizeDicRelativePath(match.Entry.IsoOriginalPath ?? match.Entry.Path))
                    .Equals(Path.GetFileName(match.SourcePath), StringComparison.OrdinalIgnoreCase))
            .GroupBy(match => Path.GetFullPath(match.SourcePath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(match => match.Entry.Path).ToArray(), StringComparer.OrdinalIgnoreCase);
        var independentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var discEvidence = new Dictionary<string, AliasOrderingEvidence[]>(StringComparer.OrdinalIgnoreCase);
        var mappedParents = new Dictionary<string, string>(parents, StringComparer.OrdinalIgnoreCase);
        var sourceParents = relativePaths.Values.Select(GetDicParentPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string target in inspection.Entries.Select(e => GetDicParentPath(NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (mappedParents.ContainsKey(target)) continue;
            foreach (var anchor in parents.OrderByDescending(p => p.Key.Length))
            {
                if (anchor.Key.Length > 0 && !target.StartsWith(anchor.Key + "/", StringComparison.OrdinalIgnoreCase)) continue;
                string suffix = target[anchor.Key.Length..].TrimStart('/');
                string candidate = anchor.Value.Length == 0 ? suffix : anchor.Value + "/" + suffix;
                var exact = sourceParents.Where(p => p.Equals(candidate, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (exact.Length != 1 || mappedParents.Values.Contains(exact[0], StringComparer.OrdinalIgnoreCase)) continue;
                mappedParents[target] = exact[0]; break;
            }
        }
        foreach (var parent in mappedParents)
        {
            token.ThrowIfCancellationRequested();
            var aliases = inspection.Entries.Where(e => e.RequiresSource && !e.IsSpecial && (e.IsoFileFlags & 0x84) == 0)
                .Where(e => GetDicParentPath(NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path)).Equals(parent.Key, StringComparison.OrdinalIgnoreCase))
                .Select(ParseNumericRankAlias).OfType<NumericRankAlias>().ToArray();
            var families = new List<(List<NumericRankAlias> Entries, FileInfo[] Sources)>();
            foreach (var extension in aliases.GroupBy(a => a.Extension, StringComparer.OrdinalIgnoreCase))
            {
                var remaining = extension.ToList();
                while (remaining.Count > 0)
                {
                    var family = new List<NumericRankAlias> { remaining[0] };
                    var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { remaining[0].Prefix };
                    remaining.RemoveAt(0); bool added;
                    do
                    {
                        added = false;
                        for (int n = remaining.Count - 1; n >= 0; n--)
                            if (prefixes.Any(p => p.StartsWith(remaining[n].Prefix, StringComparison.OrdinalIgnoreCase) || remaining[n].Prefix.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                            { family.Add(remaining[n]); prefixes.Add(remaining[n].Prefix); remaining.RemoveAt(n); added = true; }
                    } while (added);
                    if (family.Count < 2) continue;
                    string prefix = family.OrderBy(a => a.Prefix.Length).First().Prefix;
                    var familyPaths = family.Select(alias => alias.Entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    // A literal short filename can share a long-name family's
                    // prefix without consuming an alias number. Retain family
                    // anchors, but exclude independently proven literal siblings.
                    var candidates = files.Where(f => relativePaths.TryGetValue(f.FullName, out string? path) &&
                        (!literalClaims.TryGetValue(f.FullName, out var owners) || owners.All(familyPaths.Contains)) &&
                        GetDicParentPath(path).Equals(parent.Value, StringComparison.OrdinalIgnoreCase) &&
                        JolietSourceBelongsToNumericShortAliasFamily(f.Name, prefix, extension.Key)).ToArray();
                    if (candidates.Length == family.Count) families.Add((family, candidates));
                }
            }
            var validModels = new List<Dictionary<string, (SkeletonContentEntry Entry, FileInfo Source)>>();
            var localModels = families.ToDictionary(f => f.Entries,
                _ => new List<Dictionary<string, (SkeletonContentEntry Entry, FileInfo Source)>>());
            foreach (var ordering in orderings)
            {
                int modelIndex = Array.IndexOf(orderings, ordering);
                var proposals = new Dictionary<string, (SkeletonContentEntry, FileInfo)>(StringComparer.OrdinalIgnoreCase);
                int anchors = 0; bool contradiction = false;
                foreach (var family in families)
                {
                    token.ThrowIfCancellationRequested();
                    var candidates = family.Sources.OrderBy(f => f.Name, ordering).ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
                    var ranked = AllocateNumericRankAliases(family.Entries, candidates); if (ranked is null) continue;
                    bool sizes = true, familyContradiction = false; int familyAnchors = 0;
                    for (int n = 0; n < ranked.Length; n++)
                    {
                        if (ranked[n].Entry.DataLength != candidates[n].Length) sizes = false;
                        if (matches.TryGetValue(ranked[n].Entry.Path, out var match) && IsIndependent(match) &&
                            (match.MatchMethod == "exact" || match.Entry.Sha1 is not null ||
                             family.Sources.Count(f => f.Length == ranked[n].Entry.DataLength &&
                                (ranked[n].Entry.RecordingTime is not DateTimeOffset t || SourceTimestampMatchesDicRecordingTime(f, t))) == 1))
                        {
                            independentPaths.Add(match.Entry.Path);
                            if (!Path.GetFullPath(match.SourcePath).Equals(candidates[n].FullName, StringComparison.OrdinalIgnoreCase))
                            { contradiction = true; familyContradiction = true; }
                            else { anchors++; familyAnchors++; }
                        }
                    }
                    if (!sizes || familyContradiction)
                    {
                        // A separately copied trailing alias can interrupt an
                        // otherwise sorted family. Remove only independently
                        // proven trailing additions; never discard an unresolved
                        // entry to make an ordering fit.
                        var retained = family.Entries.ToList();
                        var retainedSources = family.Sources.ToList();
                        for (int removed = 0; removed < 4 && retained.Count > 3; removed++)
                        {
                            var tail = retained.OrderBy(a => a.Number).Last();
                            if (!matches.TryGetValue(tail.Entry.Path, out var owner) || !IsIndependent(owner) ||
                                retainedSources.Count(f => f.Length == tail.Entry.DataLength) != 1) break;
                            var earlier = retained.Where(a => a.Number < tail.Number && matches.TryGetValue(a.Entry.Path, out var proven) &&
                                IsIndependent(proven) && retainedSources.Count(f => f.Length == a.Entry.DataLength) == 1)
                                .OrderBy(a => a.Number).LastOrDefault();
                            if (earlier is null || ordering.Compare(Path.GetFileName(matches[earlier.Entry.Path].SourcePath), Path.GetFileName(owner.SourcePath)) <= 0) break;
                            retained.Remove(tail); retainedSources.RemoveAll(f => f.FullName.Equals(owner.SourcePath, StringComparison.OrdinalIgnoreCase));
                            var sorted = retainedSources.OrderBy(f => f.Name, ordering).ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
                            var reduced = AllocateNumericRankAliases(retained, sorted); if (reduced is null) continue;
                            int provenCount = 0; bool valid = true;
                            var plan = new Dictionary<string, (SkeletonContentEntry, FileInfo)>(StringComparer.OrdinalIgnoreCase);
                            for (int n = 0; n < reduced.Length; n++)
                            {
                                if (reduced[n].Entry.DataLength != sorted[n].Length) { valid = false; break; }
                                if (matches.TryGetValue(reduced[n].Entry.Path, out var anchor) && IsIndependent(anchor) &&
                                    (anchor.Entry.Sha1 is not null || retainedSources.Count(f => f.Length == anchor.Entry.DataLength) == 1))
                                {
                                    if (!anchor.SourcePath.Equals(sorted[n].FullName, StringComparison.OrdinalIgnoreCase)) { valid = false; break; }
                                    provenCount++;
                                }
                                plan[reduced[n].Entry.Path] = (reduced[n].Entry, sorted[n]);
                            }
                            if (valid && provenCount >= 3) { localModels[family.Entries].Add(plan); break; }
                        }
                    }
                    string extension = family.Entries[0].Extension;
                    if (!discEvidence.TryGetValue(extension, out var evidence))
                        discEvidence[extension] = evidence = orderings.Select(_ => new AliasOrderingEvidence()).ToArray();
                    var model = evidence[modelIndex];
                    if (familyContradiction && sizes) model.Contradiction = true;
                    if (!sizes)
                        foreach (var alias in family.Entries) model.ImpossiblePaths.Add(alias.Entry.Path);
                    if (sizes)
                    {
                        var familyPlan = new Dictionary<string, (SkeletonContentEntry, FileInfo)>(StringComparer.OrdinalIgnoreCase);
                        for (int n = 0; n < ranked.Length; n++)
                            familyPlan[ranked[n].Entry.Path] = proposals[ranked[n].Entry.Path] = (ranked[n].Entry, candidates[n]);
                        if (!familyContradiction && familyAnchors >= 3) localModels[family.Entries].Add(familyPlan);
                        if (familyContradiction) model.Contradiction = true;
                        else
                        {
                            foreach (var pair in familyPlan) model.Proposals[pair.Key] = pair.Value;
                            model.Anchors += familyAnchors;
                            if (familyAnchors > 0) model.Parents.Add(parent.Key);
                        }
                    }
                }
                // Learn ordering from independent matches, never from equal sizes.
                if (!contradiction && anchors >= 3) validModels.Add(proposals);
            }
            ApplyConsensus(validModels);
            // A family with its own independent anchors need not share the allocator
            // order of every other family copied into the same directory.
            foreach (var familyModels in localModels.Values) ApplyConsensus(familyModels);

        }
        // Equal-sized families have no local size anchors. A formatter ordering
        // independently corroborated across several directories can resolve them,
        // but any contradictory anchored family rejects that disc-wide model.
        foreach (var evidence in discEvidence.Values)
        {
            var valid = evidence.Where(model => !model.Contradiction && model.Anchors >= 8 && model.Parents.Count >= 3).ToArray();
            ApplyConsensus(valid.Select(model => model.Proposals).ToList(), valid.Select(model => model.ImpossiblePaths).ToArray());
        }

        void ApplyConsensus(List<Dictionary<string, (SkeletonContentEntry Entry, FileInfo Source)>> models,
            HashSet<string>[]? impossible = null)
        {
            if (models.Count == 0) return;
            // Only independent matches and non-alias records reserve a source
            // against this consensus. New assignments below are numeric aliases
            // and cannot become blockers, so index the current blockers once.
            // Scanning every match for every proposal made large directories
            // quadratic and repeatedly parsed names and absolute paths.
            var reservedSources = matches.Values.Where(m =>
                    ParseNumericRankAlias(m.Entry) is null || independentPaths.Contains(m.Entry.Path))
                .GroupBy(m => Path.GetFullPath(m.SourcePath), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
            foreach (var proposal in models.SelectMany(model => model).GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.First()))
            {
                token.ThrowIfCancellationRequested();
                var entry = proposal.Value.Entry; var source = proposal.Value.Source;
                // Competing formatter models may agree on only part of a family.
                // Retain uncertainty wherever another valid model differs or cannot rank it.
                if (models.Where((model, index) => impossible is null || !impossible[index].Contains(proposal.Key))
                    .Any(model => !model.TryGetValue(proposal.Key, out var alternative) ||
                        !alternative.Source.FullName.Equals(source.FullName, StringComparison.OrdinalIgnoreCase))) continue;
                if (matches.TryGetValue(entry.Path, out var existing) && independentPaths.Contains(existing.Entry.Path)) continue;
                if (reservedSources.TryGetValue(source.FullName, out var owners) && owners.Any(m =>
                    m.Entry.Path != entry.Path && m.Entry.ExtentLba != entry.ExtentLba)) continue;
                matches[entry.Path] = new(entry, source.FullName, "", false, ProvenAliasRankMethod, relativePaths[source.FullName]);
            }
        }
    }
    private sealed class AliasOrderingEvidence
    {
        public Dictionary<string, (SkeletonContentEntry Entry, FileInfo Source)> Proposals { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Parents { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ImpossiblePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Anchors { get; set; }
        public bool Contradiction { get; set; }
    }
    private static NumericRankAlias? ParseNumericRankAlias(SkeletonContentEntry entry)
    {
        string name = GetDicFilename(NormalizeDicRelativePath(entry.IsoOriginalPath ?? entry.Path));
        var match = Regex.Match(name, @"^(?<prefix>[\p{L}\p{Nd}_]{1,6})~(?<n>[1-9][0-9]{0,5})(?:\.(?<ext>[^.]+))?$", RegexOptions.CultureInvariant);
        return match.Success ? new(entry, match.Groups["prefix"].Value.ToUpperInvariant(), int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture), match.Groups["ext"].Value.ToUpperInvariant()) : null;
    }
    private static NumericRankAlias[]? AllocateNumericRankAliases(List<NumericRankAlias> family, FileInfo[] candidates)
    {
        var targets = family.ToDictionary(a => Alias(a.Prefix, a.Number), StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var ranked = new NumericRankAlias[candidates.Length]; int counter = 1;
        for (int n = 0; n < candidates.Length; n++)
        {
            string stem = new(Path.GetFileNameWithoutExtension(candidates[n].Name).Normalize(NormalizationForm.FormC).Select(char.ToUpperInvariant).Where(ch => char.IsLetterOrDigit(ch) || ch == '_').ToArray());
            if (stem.Length == 0) return null;
            // A new six-character prefix may retain ~1, while collisions resume
            // the counter shared by shorter prefixes.
            string key = Alias(stem[..Math.Min(6, stem.Length)], 1);
            if (used.Contains(key) || !targets.ContainsKey(key))
            { counter++; int width = 7 - counter.ToString(CultureInfo.InvariantCulture).Length; if (width < 1) return null; key = Alias(stem[..Math.Min(width, stem.Length)], counter); }
            if (!targets.TryGetValue(key, out var target) || !used.Add(key)) return null; ranked[n] = target;
        }
        return used.Count == targets.Count ? ranked : null;
        static string Alias(string prefix, int number) => prefix + "~" + number.ToString(CultureInfo.InvariantCulture);
    }
}
