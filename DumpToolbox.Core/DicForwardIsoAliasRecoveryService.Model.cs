using static DumpToolbox.Core.DicJolietNativeNamespace;
using System.Globalization;
using System.Security.Cryptography;

namespace DumpToolbox.Core;

public sealed partial class DicForwardIsoAliasRecoveryService
{
    internal const string CandidateMethod = "DIC complete forward ISO alias candidate; unverified";
    private sealed record SourceFile(string Relative, string Actual, long Length, DateTimeOffset Time, string Digest);
    private sealed record SourceTree(string[] Directories, SourceFile[] Files);
    private sealed record SourcePlan(SourceTree Tree, IReadOnlyDictionary<string, string> Parents,
        IReadOnlyDictionary<string, SkeletonSourceMatch> Matches, bool Changed, int CollisionParents, bool MetadataRoleCandidate = false);

    internal static string ProjectComponent(string value, int width)
        => new(value.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_').Take(width).ToArray());

    internal static IReadOnlyList<string>? AllocateFileAliases(IReadOnlyList<string> orderedNames)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var result = new List<string>();
        foreach (string name in orderedNames)
        {
            if (!SafeSourceFileComponent(name)) return null;
            int dot = name.LastIndexOf('.'); string stem = dot < 0 ? name : name[..dot], extension = dot < 0 ? "" : name[(dot + 1)..];
            if (stem.Length == 0) return null;
            stem = ProjectComponent(stem, stem.Length); extension = ProjectComponent(extension, 3);
            string Alias(string part) => part + (extension.Length == 0 ? "" : "." + extension);
            string alias = Alias(stem[..Math.Min(8, stem.Length)]); int suffix = 2;
            while (used.Contains(alias))
            {
                string digits = suffix.ToString(CultureInfo.InvariantCulture); if (digits.Length >= 8 || suffix > 100000) return null;
                alias = Alias(stem[..Math.Min(8 - digits.Length, stem.Length)] + digits); suffix++;
            }
            used.Add(alias); result.Add(alias);
        }
        return result;
    }

    internal static IReadOnlyList<string>? AllocateClosedDirectoryAliases(IReadOnlyList<string> names)
    {
        if (names.Count > 4096 || names.Any(name => !SafeComponent(name)) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return null;
        var result = names.Select(name => ProjectComponent(name, 8)).ToArray();
        foreach (var group in names.Select((name, index) => (name, index)).GroupBy(p => result[p.index], StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() == 1) continue;
            var members = group.ToArray();
            // Only a literal component occupying its own spelling plus one
            // longer colliding component closes this first-unused decimal pair.
            if (members.Length != 2 || members.Any(p => p.name.Contains('.'))) return null;
            var literal = members.Where(p => p.name.Equals(group.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (literal.Length != 1) return null;
            var longer = members.Single(p => p.index != literal[0].index);
            if (longer.name.Length <= 8) return null;
            result[longer.index] = ProjectComponent(longer.name, 7) + "2";
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).Count() == result.Length ? result : null;
    }

    private static bool NoAncestorLinks(string root)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(root)); directory is not null; directory = directory.Parent)
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static SourceTree? EnumerateSource(string root, CancellationToken token)
    {
        root = Path.GetFullPath(root); if (!NoAncestorLinks(root)) return null;
        var pending = new Stack<string>(); pending.Push(root); var directories = new List<string> { "" }; var files = new List<SourceFile>();
        var decoded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" }; int count = 0;
        while (pending.TryPop(out string? parent))
            foreach (string path in Directory.EnumerateFileSystemEntries(parent))
            {
                token.ThrowIfCancellationRequested();
                string relative = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, path)).Replace('\\', '/');
                var attributes = File.GetAttributes(path); if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return null;
                string[] parts = relative.Split('/');
                if (++count > 100000 || parts.Length > 64 || !parts.SkipLast(1).All(SafeComponent) ||
                    !((attributes & FileAttributes.Directory) != 0 ? SafeComponent(parts[^1]) : SafeSourceFileComponent(parts[^1])) || !decoded.Add(relative)) return null;
                if ((attributes & FileAttributes.Directory) != 0) { directories.Add(relative); pending.Push(path); continue; }
                var info = new FileInfo(path);
                files.Add(new(relative, info.FullName, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), ""));
            }
        return new(directories.OrderBy(d => d, StringComparer.Ordinal).ToArray(), files.OrderBy(f => f.Relative, StringComparer.Ordinal).ToArray());
    }

    private static SourcePlan? BuildPlan(NativeEvidence native, SourceTree tree,
        IReadOnlyDictionary<string, SkeletonSourceMatch> baseline)
        => BuildPlanCore(native, tree, baseline, false);

    // Physical allocation order is relaxed only inside an image-hash trial.
    // This alternate never supplies default filesystem naming evidence.
    private static SourcePlan? BuildRecoveryPlan(NativeEvidence native, SourceTree tree,
        IReadOnlyDictionary<string, SkeletonSourceMatch> baseline)
        => BuildPlan(native, tree, baseline) ?? BuildPlanCore(native, tree, baseline, true);

    private static SourcePlan? BuildPlanCore(NativeEvidence native, SourceTree tree,
        IReadOnlyDictionary<string, SkeletonSourceMatch> baseline, bool metadataRoleCandidate)
    {
        if (tree.Directories.Length != native.Directories.Count || tree.Files.Length != native.Files.Count) return null;
        // Full-component directory projection is independent of all leaf claims.
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        parents[""] = "";
        foreach (var directory in native.Directories)
        {
            if (!parents.TryGetValue(directory.Path, out var sourceParent)) return null;
            var sourceChildren = tree.Directories.Where(path => path != "" && Parent(path) == sourceParent).ToArray();
            var targetChildren = native.Directories.Where(child => child.Path != "" && child.Parent == directory.Path).ToArray();
            if (sourceChildren.Length != targetChildren.Length) return null;
            var aliases = AllocateClosedDirectoryAliases(sourceChildren.Select(Leaf).ToArray());
            if (aliases is null) return null;
            for (int n = 0; n < sourceChildren.Length; n++)
            {
                var target = targetChildren.Where(child => child.Name.Equals(aliases[n], StringComparison.OrdinalIgnoreCase)).ToArray();
                if (target.Length != 1 || !parents.TryAdd(target[0].Path, sourceChildren[n]) ||
                    sourceChildren[n].Split('/').Length != target[0].Path.Split('/').Length) return null;
            }
        }
        if (parents.Count != tree.Directories.Length || parents[""] != "" || parents.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != parents.Count) return null;
        var nativeGroups = native.Files.GroupBy(f => Parent(f.Path), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var sourceGroups = tree.Files.GroupBy(f => Parent(f.Relative), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.OrderBy(f => Leaf(f.Relative), StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        var matches = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase); int collisionParents = 0;
        foreach (var directory in native.Directories)
        {
            var targets = nativeGroups.GetValueOrDefault(directory.Path, []); var files = sourceGroups.GetValueOrDefault(parents[directory.Path], []);
            if (targets.Length != files.Length || targets.Length > 4096) return null;
            if (targets.Length == 0) continue;
            var allocated = AllocateFileAliases(files.Select(f => Leaf(f.Relative)).ToArray()); if (allocated is null) return null;
            var childNames = native.Directories.Where(d => d.Path != "" && d.Parent == directory.Path).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (allocated.Any(childNames.Contains)) return null; // Shared file/directory collision policy is not modeled.
            var byAlias = targets.ToDictionary(f => Leaf(f.Path), StringComparer.Ordinal); var group = new List<(NativeFile Native, SourceFile Source)>();
            for (int n = 0; n < files.Length; n++)
                if (byAlias.TryGetValue(allocated[n], out var target) && target.Length == files[n].Length && target.Time.ToUniversalTime() == files[n].Time.ToUniversalTime()) group.Add((target, files[n]));
                else break;
            bool closes = group.Count == files.Length && group.Select(p => p.Native.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() == files.Length &&
                (group.Zip(group.Skip(1)).All(p => p.First.Native.Extent <= p.Second.Native.Extent) ||
                 metadataRoleCandidate && IndependentlyClosedGroup(group));
            if (closes)
            {
                var projectedLeaves = files.Select(f => { string name = Leaf(f.Relative); int dot = name.LastIndexOf('.'); return ProjectComponent(dot < 0 ? name : name[..dot], 8) + (dot < 0 ? "" : "." + ProjectComponent(name[(dot + 1)..], 3)); }).ToArray();
                if (projectedLeaves.Distinct(StringComparer.OrdinalIgnoreCase).Count() != projectedLeaves.Length) collisionParents++;
            }
            else
            {
                // A failed physical-order group may retain only an independently
                // complete literal bijection; no partial lossy group survives.
                group.Clear();
                foreach (var target in targets)
                {
                    var literal = files.Where(f => Leaf(f.Relative).Equals(Leaf(target.Path), StringComparison.OrdinalIgnoreCase) && f.Length == target.Length && f.Time.ToUniversalTime() == target.Time.ToUniversalTime()).ToArray();
                    if (literal.Length != 1) return null; group.Add((target, literal[0]));
                }
            }
            foreach (var pair in group)
                matches[pair.Native.Entry.Path] = new(pair.Native.Entry, pair.Source.Actual, "", false, CandidateMethod, pair.Source.Relative);
        }
        if (matches.Count != native.Files.Count || matches.Values.Select(m => m.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tree.Files.Length || collisionParents == 0) return null;
        bool changed = matches.Any(p => !baseline.TryGetValue(p.Key, out var old) || !string.Equals(old.SourcePath, p.Value.SourcePath, StringComparison.OrdinalIgnoreCase) || old.SourceRelativePath != p.Value.SourceRelativePath ||
            !DicLogImportService.MatchMethodProvesJolietIdentity(old.MatchMethod));
        return changed ? new(tree, parents, matches, true, collisionParents, metadataRoleCandidate) : null;
    }

    private static string BaseFileAlias(string name)
    {
        int dot = name.LastIndexOf('.');
        return ProjectComponent(dot < 0 ? name : name[..dot], 8) +
            (dot < 0 ? "" : "." + ProjectComponent(name[(dot + 1)..], 3));
    }

    internal static bool ForwardAliasCompatible(string source, string alias)
    {
        if (BaseFileAlias(source).Equals(alias, StringComparison.OrdinalIgnoreCase)) return true;
        int dot = source.LastIndexOf('.'), targetDot = alias.LastIndexOf('.');
        string stem = ProjectComponent(dot < 0 ? source : source[..dot], source.Length);
        string extension = dot < 0 ? "" : ProjectComponent(source[(dot + 1)..], 3);
        string targetStem = targetDot < 0 ? alias : alias[..targetDot];
        if (!(targetDot < 0 ? "" : alias[(targetDot + 1)..]).Equals(extension, StringComparison.OrdinalIgnoreCase)) return false;
        for (int digits = 1; digits < targetStem.Length && digits < 8; digits++)
        {
            string suffix = targetStem[^digits..];
            if (suffix[0] == '0' || !int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < 2) continue;
            string prefix = targetStem[..^digits];
            if (prefix.Length == Math.Min(8 - digits, stem.Length) && stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IndependentlyClosedGroup(IReadOnlyList<(NativeFile Native, SourceFile Source)> group)
    {
        // Count every edge before claims. A counter family needs its literal
        // source anchor; indistinguishable long names cannot anchor each other.
        var families = group.GroupBy(p => BaseFileAlias(Leaf(p.Source.Relative)), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var pair in group)
        {
            var family = families[BaseFileAlias(Leaf(pair.Source.Relative))];
            if (family.Length == 1 || family.Count(p => Leaf(p.Source.Relative).Equals(
                    BaseFileAlias(Leaf(p.Source.Relative)), StringComparison.OrdinalIgnoreCase)) == 1) continue;
            bool Edge(NativeFile target, SourceFile file) => target.Length == file.Length &&
                target.Time.ToUniversalTime() == file.Time.ToUniversalTime() && ForwardAliasCompatible(Leaf(file.Relative), Leaf(target.Path));
            if (group.Count(p => Edge(pair.Native, p.Source)) != 1 || group.Count(p => Edge(p.Native, pair.Source)) != 1) return false;
        }
        return true;
    }

    private static bool SamePlan(SourcePlan first, SourcePlan second) =>
        first.MetadataRoleCandidate == second.MetadataRoleCandidate && first.Tree.Directories.SequenceEqual(second.Tree.Directories, StringComparer.Ordinal) && first.Tree.Files.SequenceEqual(second.Tree.Files) &&
        first.Matches.Count == second.Matches.Count && first.Matches.All(p => second.Matches.TryGetValue(p.Key, out var other) && p.Value.SourceRelativePath == other.SourceRelativePath);
}
