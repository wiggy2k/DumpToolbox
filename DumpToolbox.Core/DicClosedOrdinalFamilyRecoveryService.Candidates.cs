namespace DumpToolbox.Core;

public sealed partial class DicClosedOrdinalFamilyRecoveryService
{
    internal const string CandidateMethod = "DIC closed ordinal-family candidate; unverified";
    private sealed record LiveSource(DicClosedOrdinalFamilyModel.Source Fact, string ActualPath);
    private sealed record SourcePlan(string Policy, IReadOnlyDictionary<string, SkeletonSourceMatch> Matches);

    private static string Normalize(string path) => System.Text.RegularExpressions.Regex.Replace(
        path.Replace('\\', '/').Trim('/'), @";\d+(?=/|$)", "");

    internal static bool IsUnverifiedOrdinalMethod(string method) =>
        method.Equals("DICSimulator ZERO_BASED_TERMINAL_ORDINAL_FAMILY", StringComparison.OrdinalIgnoreCase) ||
        method.Equals("DICSimulator AFFINE_ALIAS_INDEX_FROM_PROVEN_FAMILY", StringComparison.OrdinalIgnoreCase) ||
        method.Equals("DICSimulator LEXICAL_ALIAS_RANK_FROM_PROVEN_FAMILY", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<SourcePlan> BuildPlans(SkeletonInspectionResult inspection,
        string sourceDirectory, CancellationToken token)
    {
        var entries = inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 2) == 0).ToArray();
        if (entries.Length is < 2 or > 20000 || entries.Any(e => !e.CanRestore || e.DataLength < 0 ||
            e.ContainsMode2Form2 || e.Extents is { Count: > 1 } || (e.IsoFileFlags & 0x84) != 0 ||
            (e.IsoRecordExtentLba ?? e.ExtentLba) < inspection.BaseLba ||
            (e.IsoRecordExtentLba ?? e.ExtentLba) + (e.DataLength + 2047) / 2048 > inspection.BaseLba + inspection.SectorCount)) return [];
        var targets = entries.Select(e => new DicClosedOrdinalFamilyModel.Target(
            Normalize(e.IsoOriginalPath ?? e.Path), e.IsoRecordExtentLba ?? e.ExtentLba, e.DataLength, e.RecordingTime)).ToArray();
        if (targets.Count(t => t.Path.Contains('~')) < 2) return [];
        string root = Path.GetFullPath(sourceDirectory);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return [];
        var pending = new Stack<string>(); pending.Push(root);
        var files = new List<LiveSource>(); int count = 0;
        while (pending.TryPop(out string? parent))
            foreach (string path in Directory.EnumerateFileSystemEntries(parent))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if (++count > 20000 || (attributes & FileAttributes.ReparsePoint) != 0 ||
                    Path.GetRelativePath(root, path).Count(c => c is '/' or '\\') >= 64) return [];
                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                var info = new FileInfo(path);
                files.Add(new(new(Normalize(DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, path))),
                    info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)), info.FullName));
            }
        var model = DicClosedOrdinalFamilyModel.Evaluate(targets, files.Select(f => f.Fact).ToArray());
        var result = new List<SourcePlan>();
        if (model.Plans.Count == 0) return result;
        var literalFiles = files.ToDictionary(f => f.Fact.Relative, StringComparer.OrdinalIgnoreCase);
        var filesBySize = files.GroupBy(f => f.Fact.Bytes).ToDictionary(g => g.Key, g => g.ToArray());
        var targetsBySize = targets.GroupBy(t => t.Bytes).ToDictionary(g => g.Key, g => g.ToArray());
        var entriesByPath = entries.ToDictionary(e => Normalize(e.IsoOriginalPath ?? e.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var plan in model.Plans)
        {
            var familyPairs = plan.Pairs.ToDictionary(p => p.Target, StringComparer.OrdinalIgnoreCase);
            var assigned = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
            {
                var entry = entriesByPath[target.Path];
                LiveSource? selected = familyPairs.TryGetValue(target.Path, out var pair) ? literalFiles[pair.Source] : null;
                if (selected is null)
                {
                    if (literalFiles.TryGetValue(target.Path, out var literal) && literal.Fact.Bytes == target.Bytes) selected = literal;
                    else
                    {
                        var intrinsic = filesBySize.GetValueOrDefault(target.Bytes, []).Where(f => Compatible(f.Fact.Relative, target.Path)).ToArray();
                        if (intrinsic.Length == 1 && targetsBySize[target.Bytes].Count(t => Compatible(intrinsic[0].Fact.Relative, t.Path)) == 1)
                            selected = intrinsic[0];
                    }
                }
                if (selected is null) break;
                assigned[entry.Path] = new(entry, selected.ActualPath, "", false, CandidateMethod, selected.Fact.Relative);
            }
            if (assigned.Count == entries.Length && assigned.Values.Select(m => m.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == entries.Length)
                result.Add(new(plan.Policy, assigned));
        }
        return result.Count == model.Plans.Count ? result : [];
    }

    private static bool Compatible(string source, string target) => source.Equals(target, StringComparison.OrdinalIgnoreCase) ||
        SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(source, target) ||
        SkeletonResurrectionService.DonorJolietPathMatchesIsoCollisionAlias(source, target);
}
