using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal const string CompleteOpaqueParentMatchMethod = "DIC-proven complete opaque-alias parent + filename, size and time";

    internal static void MatchCompleteOpaqueAliasParents(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, CancellationToken token)
    {
        string Primary(SkeletonContentEntry e) => NormalizeDicRelativePath(e.IsoOriginalPath ?? e.Path);
        var entries = inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 0x84) == 0 && e.DataLength > 0).ToArray();
        var sources = files.Where(f => relativePaths.ContainsKey(f.FullName))
            .GroupBy(f => GetDicParentPath(NormalizeDicRelativePath(relativePaths[f.FullName])), StringComparer.OrdinalIgnoreCase).ToArray();
        var proposals = new List<(string Parent, string Source, (SkeletonContentEntry Entry, FileInfo File)[] Pairs)>();
        foreach (var group in entries.GroupBy(e => GetDicParentPath(Primary(e)), StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            string parent = group.Key, leaf = GetDicFilename(parent), outer = GetDicParentPath(parent);
            if (!Regex.IsMatch(leaf, @"^[A-Z0-9_]{2}[0-9A-F]{4}~[1-9]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
            var targets = group.ToArray();
            if (targets.Length < 2 ||
                inspection.Entries.Any(e => !e.IsSpecial && Primary(e).StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase) &&
                    !GetDicParentPath(Primary(e)).Equals(parent, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var source in sources)
            {
                // Ancestors must be literal, and this candidate is a flat complete
                // folder proof, not a prediction of the four checksum characters.
                if (!GetDicParentPath(source.Key).Equals(outer, StringComparison.OrdinalIgnoreCase) || source.Count() != targets.Length) continue;
                string sourceLeaf = GetDicFilename(source.Key);
                if (sourceLeaf.Length <= 8 || !sourceLeaf.StartsWith(leaf[..2], StringComparison.OrdinalIgnoreCase) ||
                    sourceLeaf.Any(c => c > 127)) continue;
                string fullParent = Path.GetDirectoryName(source.First().FullName)!;
                if (Directory.EnumerateDirectories(fullParent).Any()) continue;
                var pairs = new List<(SkeletonContentEntry Entry, FileInfo File)>();
                foreach (var entry in targets)
                {
                    var candidates = source.Where(f => f.Length == entry.DataLength &&
                        JolietComponentProjectsToIsoComponent(DiscExtractionHostNames.Decode(Path.GetFileName(f.FullName)), GetDicFilename(Primary(entry)), true) &&
                        (entry.RecordingTime is not DateTimeOffset time || SourceTimestampMatchesDicRecordingTime(f, time))).ToArray();
                    if (candidates.Length != 1) break;
                    pairs.Add((entry, candidates[0]));
                }
                if (pairs.Count != targets.Length || pairs.Select(p => p.File.FullName).Distinct(GetPathComparer()).Count() != targets.Length) continue;
                proposals.Add((parent, source.Key, pairs.ToArray()));
            }
        }
        foreach (var proposal in proposals)
        {
            if (proposals.Count(p => p.Parent.Equals(proposal.Parent, StringComparison.OrdinalIgnoreCase)) != 1 ||
                proposals.Count(p => p.Source.Equals(proposal.Source, StringComparison.OrdinalIgnoreCase)) != 1) continue;
            if (proposal.Pairs.Any(pair => !matches.ContainsKey(pair.Entry.Path))) continue;
            if (proposal.Pairs.Any(pair => matches[pair.Entry.Path].IsXa || matches[pair.Entry.Path].SourceImageLba is not null ||
                !GetPathComparer().Equals(Path.GetFullPath(matches[pair.Entry.Path].SourcePath), pair.File.FullName))) continue;
            var paths = proposal.Pairs.Select(p => p.Entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (matches.Values.Any(m => !paths.Contains(m.Entry.Path) && proposal.Pairs.Any(p =>
                GetPathComparer().Equals(p.File.FullName, Path.GetFullPath(m.SourcePath))))) continue;
            foreach (var pair in proposal.Pairs)
                matches[pair.Entry.Path] = matches[pair.Entry.Path] with
                { MatchMethod = CompleteOpaqueParentMatchMethod, SourceRelativePath = relativePaths[pair.File.FullName] };
        }
    }
}
