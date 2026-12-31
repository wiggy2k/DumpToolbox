namespace DumpToolbox.Core;

public sealed partial class DicJolietPathTableOrderingRecoveryService
{
    private static Dictionary<string, string>? MapPairedSourceAncestry(SkeletonInspectionResult inspection,
        IReadOnlyList<Node> primary, IReadOnlyList<Node> supplementary,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, Func<long, byte[]?> read, CancellationToken token)
    {
        if (primary.Select(n => n.Extent).Distinct().Count() != primary.Count ||
            supplementary.Select(n => n.Extent).Distinct().Count() != supplementary.Count) return null;
        var primaryPaths = primary.ToDictionary(n => n.Path, StringComparer.OrdinalIgnoreCase);
        var sourcePaths = supplementary.ToDictionary(n => n.Path, StringComparer.OrdinalIgnoreCase);
        var forward = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["/"] = "/" };
        var reverse = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["/"] = "/" };
        bool Bind(string from, string to)
        {
            if (!primaryPaths.ContainsKey(from) || !sourcePaths.ContainsKey(to) ||
                forward.TryGetValue(from, out var oldSource) && !oldSource.Equals(to, StringComparison.Ordinal) ||
                reverse.TryGetValue(to, out var oldPrimary) && !oldPrimary.Equals(from, StringComparison.OrdinalIgnoreCase)) return false;
            forward[from] = to; reverse[to] = from; return true;
        }
        // Every validated ordinary match contributes its entire parent ancestry.
        // No earlier claim or tilde suffix can make a contradictory pair unique.
        foreach (var match in matches.Values.Where(m => !m.Entry.IsSpecial && !m.Entry.IsEmpty && m.Entry.DataLength > 0))
        {
            token.ThrowIfCancellationRequested();
            if (!inspection.Entries.Any(e => !e.IsSpecial && e.Path.Equals(match.Entry.Path, StringComparison.OrdinalIgnoreCase) &&
                    e.ExtentLba == match.Entry.ExtentLba && e.DataLength == match.Entry.DataLength) ||
                !TryComponents(match.Entry.IsoOriginalPath ?? match.Entry.Path, false, out var from) ||
                !TryComponents(match.SourceRelativePath, true, out var to) || from.Length != to.Length) return null;
            string a = "", b = "";
            for (int n = 0; n < from.Length - 1; n++)
            { a += "/" + from[n]; b += "/" + to[n]; if (!Bind(a, b)) return null; }
        }
        // Literal unchanged folders retain their independent stable-name support,
        // including empty folders. An empty renamed folder has no such anchor.
        foreach (var node in primary)
        {
            if (forward.ContainsKey(node.Path)) continue;
            string parent = primary[node.Parent - 1].Path;
            if (forward.TryGetValue(parent, out var mappedParent) &&
                sourcePaths.TryGetValue(mappedParent.TrimEnd('/') + "/" + node.Name, out var literal) &&
                !Bind(node.Path, literal.Path)) return null;
        }
        if (forward.Count != primary.Count || reverse.Count != supplementary.Count) return null;
        var native = DicLogImportService.ReadFillEvidence(inspection, token);
        foreach (var node in primary)
        {
            token.ThrowIfCancellationRequested();
            if (!forward.TryGetValue(node.Path, out var sourcePath) || !sourcePaths.TryGetValue(sourcePath, out var paired)) return null;
            var first = read(node.Extent);
            if (first is null || first[0] < 34 || first[1] != 0 || first[25] != 2 || first[26] != 0 || first[27] != 0 ||
                first[32] != 1 || first[33] != 0 || !Both(first, 2) || !Both(first, 10) || Le(first, 2) != node.Extent) return null;
            uint bytes = Le(first, 10);
            if (bytes is 0 or > 8388608 || (long)node.Extent + (bytes + 2047L) / 2048 != paired.Extent) return null;
            // The primary self allocation must be native logged bytes, not just
            // a value found in the current synthesized supplementary namespace.
            if (!native.TryGetValue(node.Extent, out var logged) || logged.Known is null ||
                new[] { 0, 1, 25, 26, 27, 32, 33 }.Concat(Enumerable.Range(2, 16)).Any(p => !logged.Known[p] || logged.Data[p] != first[p])) return null;
            string primaryParent = primary[node.Parent - 1].Path, sourceParent = supplementary[paired.Parent - 1].Path;
            if (!forward.TryGetValue(primaryParent, out var mappedParent) || !mappedParent.Equals(sourceParent, StringComparison.Ordinal)) return null;
        }
        return forward;
    }

    private static bool TryComponents(string? path, bool relative, out string[] components)
    {
        components = [];
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normalized = path.Replace('\\', '/');
        if (relative && normalized.StartsWith('/') || normalized.Contains("//", StringComparison.Ordinal)) return false;
        components = normalized.TrimStart('/').Split('/');
        return components.Length is > 0 and <= 128 && components.All(p => p.Length > 0 && p is not ("." or "..") &&
            p[^1] is not ('.' or ' ') && !p.Any(c => c > 127 || char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|'));
    }
}
