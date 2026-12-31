using System.Globalization;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    // A complete plain 8.3 collision allocator: truncated first member, then
    // decimal suffixes starting at 2. These are hash-trial plans, never trusted
    // pathname assignments or a default selected from an unidentified writer.
    internal static IReadOnlyList<Dictionary<string, SkeletonSourceMatch>> BuildPlainNumericAliasPlans(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, CancellationToken token, bool allowClosedUnanchoredFamilies = false, IProgress<string>? progress = null,
        bool includeEmptyFiles = false)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) || !Directory.Exists(sourceDirectory) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return [];
        try
        {
            for (var parent = new DirectoryInfo(Path.GetFullPath(sourceDirectory)); parent is not null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return [];
            var files = Directory.EnumerateFiles(sourceDirectory, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
                .Select(path => new FileInfo(path)).ToArray();
            if (files.Length > 100000) return [];
            var relative = files.ToDictionary(f => f.FullName,
                f => NormalizeDicRelativePath(DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, f.FullName))), GetPathComparer());
            var parents = BuildDicProvenParentMap(matches.Values, relative);
            var plans = new List<Dictionary<string, SkeletonSourceMatch>>();
            static string Clean(string s) => new(s.ToUpperInvariant().Select(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' ? c : '_').ToArray());
            static (string Stem, string Ext) Project(string leaf)
            {
                string stem = Clean(Path.GetFileNameWithoutExtension(leaf)), ext = Clean(Path.GetExtension(leaf).TrimStart('.'));
                return (stem[..Math.Min(8, stem.Length)], ext[..Math.Min(3, ext.Length)]);
            }
            static int StemCompare(string a, string b, StringComparer comparer)
            {
                int c = comparer.Compare(Path.GetFileNameWithoutExtension(a), Path.GetFileNameWithoutExtension(b));
                if (c == 0) c = comparer.Compare(Path.GetExtension(a), Path.GetExtension(b));
                return c != 0 ? c : StringComparer.Ordinal.Compare(a, b);
            }
            foreach (var model in new (string Name, IComparer<string> Comparer)[]
            {
                ("case-sensitive filename", StringComparer.Ordinal), ("case-folded filename", StringComparer.OrdinalIgnoreCase),
                ("case-sensitive stem", Comparer<string>.Create((a,b) => StemCompare(a,b,StringComparer.Ordinal))),
                ("case-folded stem", Comparer<string>.Create((a,b) => StemCompare(a,b,StringComparer.OrdinalIgnoreCase)))
            })
            {
                var comparer = model.Comparer;
                var proposed = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase); bool changed = false;
                foreach (var parent in parents)
                {
                    token.ThrowIfCancellationRequested();
                    var entries = inspection.Entries.Where(e => e.CanRestore && !e.IsSpecial &&
                        (e.RequiresSource && e.DataLength > 0 || includeEmptyFiles && e.IsEmpty && e.DataLength == 0) &&
                        !e.ContainsMode2Form2 && (e.IsoFileFlags & 0x84) == 0 && e.Extents is not { Count: > 1 } &&
                        GetDicParentPath(NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path)).Equals(parent.Key, StringComparison.OrdinalIgnoreCase))
                        .GroupBy(e => GetDicFilename(NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path)), StringComparer.OrdinalIgnoreCase)
                        .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
                    var siblings = files.Where(f => GetDicParentPath(relative[f.FullName]).Equals(parent.Value, StringComparison.OrdinalIgnoreCase));
                    foreach (var family in siblings.GroupBy(f => Project(GetDicFilename(relative[f.FullName]))))
                    {
                        if (family.Key.Stem.Length != 8 || family.Count() < (allowClosedUnanchoredFamilies ? 2 : 3) || family.Count() > 256) continue;
                        var ordered = family.OrderBy(f => GetDicFilename(relative[f.FullName]), comparer)
                            .ThenBy(f => GetDicFilename(relative[f.FullName]), StringComparer.Ordinal).ToArray();
                        var changes = new List<(SkeletonContentEntry Entry, FileInfo Source)>();
                        var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase); int anchors = 0; bool valid = true;
                        for (int n = 0; n < ordered.Length; n++)
                        {
                            string number = (n + 1).ToString(CultureInfo.InvariantCulture);
                            string stem = n == 0 ? family.Key.Stem : family.Key.Stem[..(8 - number.Length)] + number;
                            string alias = stem + (family.Key.Ext.Length == 0 ? "" : "." + family.Key.Ext);
                            if (!entries.TryGetValue(alias, out var entry) || !owners.Add(entry.Path) || entry.DataLength != ordered[n].Length)
                            { valid = false; break; }
                            if (matches.TryGetValue(entry.Path, out var old) && !string.IsNullOrWhiteSpace(old.SourceRelativePath) &&
                                old.MatchMethod != EquivalentDicPayloadMatchMethod)
                            {
                                if (!Path.GetFullPath(old.SourcePath).Equals(ordered[n].FullName, StringComparison.OrdinalIgnoreCase))
                                { valid = false; break; }
                                if (entry.DataLength > 0 && (family.Count(f => f.Length == entry.DataLength) == 1 ||
                                    !string.IsNullOrWhiteSpace(entry.Sha1) && !entry.Sha1WasInferredFromZeroLength)) anchors++;
                            }
                            else changes.Add((entry, ordered[n]));
                        }
                        // Every native member of this allocator family must be in
                        // the source group, including counters beyond its last file.
                        foreach (var alias in entries.Keys)
                        {
                            string leafStem = Path.GetFileNameWithoutExtension(alias);
                            if (leafStem.Length != 8 || !Path.GetExtension(alias).TrimStart('.').Equals(family.Key.Ext, StringComparison.OrdinalIgnoreCase)) continue;
                            for (int width = 1; width < 8; width++)
                            {
                                string digits = leafStem[(8 - width)..];
                                if (digits[0] == '0' || !digits.All(char.IsAsciiDigit) ||
                                    !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int counter) || counter < 2) continue;
                                if (leafStem[..(8 - width)].Equals(family.Key.Stem[..(8 - width)], StringComparison.OrdinalIgnoreCase) &&
                                    !owners.Contains(entries[alias].Path)) { valid = false; break; }
                            }
                            if (!valid) break;
                        }
                        if (!valid || !allowClosedUnanchoredFamilies && anchors < 2 || changes.Count == 0)
                        {
                            continue;
                        }
                        foreach (var change in changes)
                        {
                            // An established literal owner outside this family may not
                            // be displaced to manufacture a closed collision sequence.
                            if (matches.Values.Any(m => !owners.Contains(m.Entry.Path) && !string.IsNullOrWhiteSpace(m.SourceRelativePath) &&
                                Path.GetFullPath(m.SourcePath).Equals(change.Source.FullName, StringComparison.OrdinalIgnoreCase)))
                            { valid = false; break; }
                        }
                        if (!valid) continue;
                        foreach (var change in changes)
                            proposed[change.Entry.Path] = new(change.Entry, change.Source.FullName, "", false,
                                GenericNamingCandidate + ": complete plain numeric collision rank", relative[change.Source.FullName]);
                        changed = true;
                    }
                }
                int stillMissing = CountMissingRequired(inspection, proposed);
                if (allowClosedUnanchoredFamilies && changed) progress?.Report($"CLOSED FAMILY: {model.Name} rank model leaves {stillMissing} required payload(s) unresolved; assignments require full-image hash verification.");
                if (changed && stillMissing == 0 &&
                    !proposed.Values.Where(m => !m.Entry.IsSpecial && (includeEmptyFiles || !m.Entry.IsEmpty) && !string.IsNullOrWhiteSpace(m.SourceRelativePath))
                        .GroupBy(m => Path.GetFullPath(m.SourcePath), GetPathComparer()).Any(g => g.Count() > 1) &&
                    !plans.Any(p => p.Count == proposed.Count && p.All(k => proposed.TryGetValue(k.Key, out var v) &&
                        Path.GetFullPath(k.Value.SourcePath).Equals(Path.GetFullPath(v.SourcePath), StringComparison.OrdinalIgnoreCase) &&
                        k.Value.SourceRelativePath == v.SourceRelativePath))) plans.Add(proposed);
            }
            return plans;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or OverflowException) { return []; }
    }
}
