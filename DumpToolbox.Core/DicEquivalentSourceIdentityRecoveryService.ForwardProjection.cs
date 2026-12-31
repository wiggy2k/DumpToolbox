using System.Security.Cryptography;

namespace DumpToolbox.Core;

public sealed partial class DicEquivalentSourceIdentityRecoveryService
{
    private const string ForwardProjectionMethod = "Generic hash-trial naming candidate: complete forward alias graph";

    internal static IReadOnlyList<Dictionary<string, SkeletonSourceMatch>> BuildForwardProjectionPlans(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sources, CancellationToken token)
    {
        var uncertain = matches.Where(p => p.Value.MatchMethod == SkeletonResurrectionService.EquivalentDicPayloadMatchMethod).ToArray();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || uncertain.Length is 0 or > 64 ||
            !Directory.Exists(sources) || inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return [];
        string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        for (var directory = new DirectoryInfo(Path.GetFullPath(sources)); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return [];
        var fixedMatches = matches.Where(p => p.Value.MatchMethod != SkeletonResurrectionService.EquivalentDicPayloadMatchMethod).ToArray();
        var fixedOwners = fixedMatches.Where(p => !p.Value.Entry.IsSpecial && File.Exists(p.Value.SourcePath))
            .Select(p => Path.GetFullPath(p.Value.SourcePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordinary = Directory.EnumerateFiles(sources, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
            .Select(p => new FileInfo(p)).Where(f => !fixedOwners.Contains(f.FullName)).ToArray();
        string Relative(string path) => DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sources, path));
        var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        byte[] Hash(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!hashes.TryGetValue(path, out var value))
            { using var input = File.OpenRead(path); hashes[path] = value = SHA256.HashData(input); }
            return value;
        }
        var options = new List<(string Key, SkeletonSourceMatch Match, string[] Files)>();
        foreach (var pair in uncertain)
        {
            token.ThrowIfCancellationRequested(); var m = pair.Value;
            if (m.IsXa || m.SourceImageLba is not null || m.SourceImageExtents is { Count: > 0 } || m.GeneratedPayload is not null ||
                m.CatalogueSource is not null || m.SourceZeroPaddingBytes != 0 || m.Entry.IsSpecial || m.Entry.DataLength <= 0 ||
                m.Entry.ContainsMode2Form2 || m.Entry.Extents is { Count: > 1 } || (m.Entry.IsoFileFlags & 0x84) != 0 ||
                !File.Exists(m.SourcePath) || (File.GetAttributes(m.SourcePath) & FileAttributes.ReparsePoint) != 0 ||
                !Path.GetFullPath(m.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(m.SourcePath).Length != m.Entry.DataLength) return [];
            for (var directory = new FileInfo(m.SourcePath).Directory; directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return [];
            byte[] expected = Hash(m.SourcePath);
            var files = ordinary.Where(f => f.Length == m.Entry.DataLength &&
                DicLogImportService.SourceJolietPathMatchesPrimaryEntry(Relative(f.FullName), m.Entry.IsoOriginalPath ?? m.Entry.Path) &&
                Hash(f.FullName).AsSpan().SequenceEqual(expected)).Select(f => f.FullName).Order(StringComparer.Ordinal).Take(9).ToArray();
            if (files.Length is 0 or > 8) return [];
            options.Add((pair.Key, m, files));
        }
        if (options.Count(o => o.Files.Length > 1) > 16) return [];
        options = options.OrderBy(o => o.Files.Length).ThenBy(o => o.Key, StringComparer.Ordinal).ToList();
        var plans = new List<Dictionary<string, SkeletonSourceMatch>>();
        var selected = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(fixedOwners, StringComparer.OrdinalIgnoreCase);
        bool Coherent(int through)
        {
            var forward = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var reverse = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rows = fixedMatches.Select(p => p.Value).Where(m => !m.Entry.IsSpecial && !string.IsNullOrWhiteSpace(m.SourceRelativePath))
                .Concat(options.Take(through).Select(o => selected[o.Key]));
            foreach (var m in rows)
            {
                var native = (m.Entry.IsoOriginalPath ?? m.Entry.Path).Replace('\\', '/').Trim('/').Split('/');
                var visible = m.SourceRelativePath!.Replace('\\', '/').Trim('/').Split('/');
                if (native.Length != visible.Length || visible.Any(p => p is "." or "..")) return false;
                for (int depth = 1; depth < native.Length; depth++)
                {
                    string n = string.Join('/', native.Take(depth)), s = string.Join('/', visible.Take(depth));
                    if (forward.TryGetValue(n, out var prior) && !prior.Equals(s, StringComparison.OrdinalIgnoreCase) ||
                        reverse.TryGetValue(s, out var owner) && !owner.Equals(n, StringComparison.OrdinalIgnoreCase)) return false;
                    forward[n] = s; reverse[s] = n;
                }
            }
            return true;
        }
        void Walk(int at)
        {
            token.ThrowIfCancellationRequested(); if (plans.Count > 32) return;
            if (at == options.Count) { plans.Add(new(selected, StringComparer.OrdinalIgnoreCase)); return; }
            var option = options[at];
            foreach (string file in option.Files)
            {
                if (!used.Add(file)) continue;
                selected[option.Key] = option.Match with { SourcePath = file, SourceRelativePath = Relative(file), MatchMethod = ForwardProjectionMethod };
                if (Coherent(at + 1)) Walk(at + 1);
                used.Remove(file);
            }
        }
        Walk(0); return plans.Count <= 32 ? plans : [];
    }
}
