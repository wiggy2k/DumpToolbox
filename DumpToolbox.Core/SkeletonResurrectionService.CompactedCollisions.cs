using System.Globalization;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal static void MatchCompactedCollisionFamilies(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, CancellationToken token)
    {
        static string Compact(string value) => new(value.ToUpperInvariant()
            .Where(ch => ch is >= 'A' and <= 'Z' or >= '0' and <= '9').ToArray());
        static (string Stem, string Ext) Projection(string name)
        {
            int dot = name.LastIndexOf('.');
            string stem = dot > 0 ? name[..dot] : name;
            string ext = dot > 0 ? name[(dot + 1)..].ToUpperInvariant() : "";
            return (new string(Compact(stem).Take(8).ToArray()), new string(ext.Take(3).ToArray()));
        }
        static string Alias(string stem, string ext, int rank)
        {
            string suffix = rank == 0 ? "" : rank.ToString(CultureInfo.InvariantCulture);
            string name = rank == 0 ? stem : stem[..(8 - suffix.Length)] + suffix;
            return ext.Length == 0 ? name : name + "." + ext;
        }
        var entries = inspection.Entries.Where(entry => entry.RequiresSource && entry.CanRestore &&
            entry.SpecialKind == SkeletonSpecialKind.None && (entry.IsoFileFlags & 0x84) == 0).ToArray();
        foreach (var parent in files.Where(file => relativePaths.ContainsKey(file.FullName))
                     .GroupBy(file => GetDicParentPath(relativePaths[file.FullName]), StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var anchors = matches.Values.Where(match => match.Entry.SpecialKind == SkeletonSpecialKind.None &&
                relativePaths.TryGetValue(match.SourcePath, out var relative) &&
                GetDicParentPath(relative).Equals(parent.Key, StringComparison.OrdinalIgnoreCase))
                .Where(match =>
                {
                    string name = GetDicFilename(relativePaths[match.SourcePath]);
                    var projection = Projection(name);
                    return projection.Stem.Length > 0 && !name.Equals(Alias(projection.Stem, projection.Ext, 0), StringComparison.OrdinalIgnoreCase) &&
                        GetDicEntryAliases(match.Entry).Any(alias => GetDicFilename(NormalizeDicRelativePath(alias))
                            .Equals(Alias(projection.Stem, projection.Ext, 0), StringComparison.OrdinalIgnoreCase));
                }).ToArray();
            if (anchors.Length < 3) continue;
            string[] primaryParents = anchors.Select(match => GetDicParentPath(NormalizeDicRelativePath(
                match.Entry.IsoOriginalPath ?? match.Entry.Path))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (primaryParents.Length != 1) continue;
            var families = parent.GroupBy(file => Projection(file.Name)).Where(group => group.Key.Stem.Length == 8 && group.Count() >= 2).ToArray();
            foreach (var family in families)
            {
                // Families with overlapping discriminator prefixes need a different
                // allocator model; do not infer independent counters for those.
                if (families.Any(other => other.Key != family.Key && other.Key.Ext == family.Key.Ext &&
                    other.Key.Stem[..7] == family.Key.Stem[..7])) continue;
                var ordered = family.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(file => file.Name, StringComparer.Ordinal).ToArray();
                var proposed = new List<(SkeletonContentEntry Entry, FileInfo File)>();
                bool valid = true;
                for (int rank = 0; rank < ordered.Length; rank++)
                {
                    string leaf = Alias(family.Key.Stem, family.Key.Ext, rank);
                    var targets = entries.Where(entry => GetDicEntryAliases(entry).Any(alias =>
                        GetDicParentPath(NormalizeDicRelativePath(alias)).Equals(primaryParents[0], StringComparison.OrdinalIgnoreCase) &&
                        GetDicFilename(NormalizeDicRelativePath(alias)).Equals(leaf, StringComparison.OrdinalIgnoreCase))).ToArray();
                    if (targets.Length != 1 || targets[0].DataLength != ordered[rank].Length ||
                        targets[0].RecordingTime is DateTimeOffset time && !SourceTimestampMatchesDicRecordingTime(ordered[rank], time) ||
                        matches.TryGetValue(targets[0].Path, out var existing) && !PathsEqual(existing.SourcePath, ordered[rank].FullName) ||
                        matches.Values.Any(match => !match.Entry.Path.Equals(targets[0].Path, StringComparison.OrdinalIgnoreCase) &&
                            PathsEqual(match.SourcePath, ordered[rank].FullName)))
                    { valid = false; break; }
                    proposed.Add((targets[0], ordered[rank]));
                }
                if (!valid || proposed.Select(pair => pair.Entry.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ordered.Length) continue;
                foreach (var pair in proposed)
                    matches[pair.Entry.Path] = new(pair.Entry, pair.File.FullName, "", false,
                        "DIC-proven compacted collision family + exact sizes and timestamps", relativePaths[pair.File.FullName]);
            }
        }
    }
}
