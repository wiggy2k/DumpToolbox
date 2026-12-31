using System.Security.Cryptography;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal const string NeroPunctuationAliasCandidate = GenericNamingCandidate + ": punctuation-insensitive Nero collision rank";

    internal static IReadOnlyList<Dictionary<string, SkeletonSourceMatch>> BuildNeroPunctuationAliasPlans(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, CancellationToken token,
        IReadOnlyList<Dictionary<string, SkeletonSourceMatch>>? ordinaryPlans = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || !Directory.Exists(sourceDirectory) ||
            !TryReadPrimaryVolumeDescriptorIdentity(inspection, inspection.SkeletonPath, out _, out var app, out _, token) ||
            !app.Contains("NERO", StringComparison.OrdinalIgnoreCase)) return [];
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return [];
        string Native(SkeletonContentEntry e) => NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path);
        string Rank(SkeletonSourceMatch m) => string.Concat(GetDicFilename(m.SourceRelativePath!).Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
        var hashes = new Dictionary<string, byte[]>(GetPathComparer());
        byte[] Hash(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!hashes.TryGetValue(path, out var value)) { using var file = File.OpenRead(path); hashes[path] = value = SHA256.HashData(file); }
            return value;
        }
        bool Ordinary(SkeletonSourceMatch m)
        {
            if (m.Entry.IsSpecial || m.IsXa || m.SourceImageLba is not null || m.SourceImageExtents is { Count: > 0 } ||
                m.GeneratedPayload is not null || m.CatalogueSource is not null || m.SourceZeroPaddingBytes != 0 ||
                m.Entry.ContainsMode2Form2 || m.Entry.Extents is { Count: > 1 } || (m.Entry.IsoFileFlags & 0x84) != 0 ||
                !File.Exists(m.SourcePath) || !Path.GetFullPath(m.SourcePath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(m.SourcePath).Length != m.Entry.DataLength || (File.GetAttributes(m.SourcePath) & FileAttributes.ReparsePoint) != 0) return false;
            for (var directory = new FileInfo(m.SourcePath).Directory; directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        var plans = new List<Dictionary<string, SkeletonSourceMatch>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var baseline in (ordinaryPlans ?? BuildNeroAliasPlans(inspection, matches, sourceDirectory, token)).Take(8))
        {
            token.ThrowIfCancellationRequested(); var proposal = new Dictionary<string, SkeletonSourceMatch>(baseline, StringComparer.OrdinalIgnoreCase);
            bool changedAny = false, valid = true;
            foreach (var group in baseline.Values.Where(m => !m.Entry.IsSpecial && m.Entry.DataLength > 0 && !string.IsNullOrWhiteSpace(m.SourceRelativePath))
                .GroupBy(m => (Parent: GetDicParentPath(Native(m.Entry)), Alias: NeroOrdinaryAlias(GetDicFilename(m.SourceRelativePath!), false))))
            {
                var rows = group.ToArray();
                if (rows.Length is < 2 or > 128 || string.IsNullOrEmpty(group.Key.Alias) || rows.Any(m => !m.SourceRelativePath!.All(c => c < 128))) continue;
                string[] aliases = Enumerable.Range(1, rows.Length).Select(n => NeroNumberedAlias(group.Key.Alias, n, false)).ToArray();
                var possible = Enumerable.Range(1, 128).Select(n => NeroNumberedAlias(group.Key.Alias, n, false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var logged = inspection.Entries.Where(e => !e.IsSpecial && GetDicParentPath(Native(e)).Equals(group.Key.Parent, StringComparison.OrdinalIgnoreCase) && possible.Contains(GetDicFilename(Native(e)))).ToArray();
                var completeAliases = aliases.ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (logged.Length != rows.Length || !completeAliases.SetEquals(logged.Select(e => GetDicFilename(Native(e)))) ||
                    !completeAliases.SetEquals(rows.Select(m => GetDicFilename(Native(m.Entry)))) ||
                    rows.Select(m => GetDicParentPath(m.SourceRelativePath!)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 ||
                    rows.Select(Rank).Distinct(StringComparer.Ordinal).Count() != rows.Length) continue;
                var ordered = rows.OrderBy(Rank, StringComparer.Ordinal).ToArray();
                var update = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase); bool changed = false;
                for (int n = 0; n < ordered.Length; n++)
                {
                    var owner = rows.Single(m => GetDicFilename(Native(m.Entry)).Equals(aliases[n], StringComparison.OrdinalIgnoreCase));
                    var source = ordered[n]; changed |= !PathsEqual(owner.SourcePath, source.SourcePath);
                    bool newIdentity = !matches.TryGetValue(owner.Entry.Path, out var original) ||
                        !PathsEqual(original.SourcePath, source.SourcePath) || original.SourceRelativePath != source.SourceRelativePath;
                    update[owner.Entry.Path] = owner with { SourcePath = source.SourcePath, SourceRelativePath = source.SourceRelativePath,
                        MatchMethod = newIdentity ? NeroPunctuationAliasCandidate : owner.MatchMethod };
                }
                if (!changed) continue;
                bool familyValid = true;
                foreach (var p in update)
                    if (!matches.TryGetValue(p.Key, out var prior) || !Ordinary(prior) || !Ordinary(p.Value) || prior.Entry != p.Value.Entry ||
                        !string.IsNullOrWhiteSpace(prior.SourceRelativePath) && (!PathsEqual(prior.SourcePath, p.Value.SourcePath) || prior.SourceRelativePath != p.Value.SourceRelativePath) ||
                        prior.Entry.DataLength != p.Value.Entry.DataLength || !Hash(prior.SourcePath).AsSpan().SequenceEqual(Hash(p.Value.SourcePath))) { familyValid = false; break; }
                // Independently owned or unequal-payload families are not
                // ambiguous byte-equivalent identities. Retain their original
                // allocator while checking eligible families with one comparer.
                if (!familyValid) continue;
                foreach (var p in update) proposal[p.Key] = p.Value;
                changedAny = true;
            }
            if (!valid || !changedAny || CountMissingRequired(inspection, proposal) != 0) continue;
            // Validate the ENTIRE base-plus-order proposal, not just the changed pair.
            foreach (var p in proposal)
            {
                if (!matches.TryGetValue(p.Key, out var prior)) { valid = false; break; }
                if (PathsEqual(prior.SourcePath, p.Value.SourcePath) && prior.SourceRelativePath == p.Value.SourceRelativePath) continue;
                string? relative = p.Value.SourceRelativePath?.Replace('\\', '/').Trim('/');
                if (!string.IsNullOrWhiteSpace(prior.SourceRelativePath) || prior.Entry != p.Value.Entry || !Ordinary(prior) || !Ordinary(p.Value) ||
                    string.IsNullOrWhiteSpace(relative) || relative.Split('/').Any(part => part is "." or "..") ||
                    !DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, p.Value.SourcePath)).Trim('/').Equals(relative, StringComparison.Ordinal) ||
                    !Hash(prior.SourcePath).AsSpan().SequenceEqual(Hash(p.Value.SourcePath))) { valid = false; break; }
            }
            if (!valid || proposal.Values.Where(m => !m.Entry.IsSpecial && File.Exists(m.SourcePath))
                    .GroupBy(m => Path.GetFullPath(m.SourcePath), GetPathComparer()).Any(g => g.Count() > 1)) continue;
            string key = string.Join('\n', proposal.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value.SourceRelativePath));
            if (seen.Add(key)) plans.Add(proposal);
        }
        return plans;
    }
}
