using static DumpToolbox.Core.DicJolietNativeNamespace;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core;

public sealed partial class DicJolietPrimaryOrderRecoveryService
{
    private sealed record SourceEvidence(IReadOnlyDictionary<string, string> Parents,
        IReadOnlyDictionary<string, SkeletonSourceMatch> Files, IReadOnlyDictionary<string, string> NativeFiles, string[] Directories, string Stamp);

    private static async Task<SourceEvidence?> ObserveSources(SkeletonInspectionResult inspection, NativeEvidence native,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string directory, CancellationToken token)
    {
        string root = Path.GetFullPath(directory); if (!NoLinks(root)) return null;
        var pending = new Stack<string>(); pending.Push(root); var dirs = new HashSet<string>(StringComparer.Ordinal) { "" };
        var files = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase); var decoded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" }; int nodes = 0;
        while (pending.TryPop(out var parent)) foreach (string path in Directory.EnumerateFileSystemEntries(parent))
        {
            token.ThrowIfCancellationRequested(); string relative = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, path)).Replace('\\', '/');
            var attributes = File.GetAttributes(path);
            if (++nodes > 100000 || relative.Split('/').Length > 64 || !relative.Split('/').All(p => SafeComponent(p) && !p.Contains(';')) ||
                !decoded.Add(relative) || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return null;
            if ((attributes & FileAttributes.Directory) != 0) { dirs.Add(relative); pending.Push(path); }
            else files.Add(relative, new FileInfo(path));
        }
        if (files.Count != native.Files.Count || dirs.Count != native.Directories.Count) return null;
        var byNative = native.Files.ToDictionary(f => f.Entry.Path, StringComparer.OrdinalIgnoreCase);
        var sourceMatches = new Dictionary<string, SkeletonSourceMatch>(StringComparer.Ordinal);
        var nativeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var forward = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [""] = "" };
        var reverse = new Dictionary<string, string>(StringComparer.Ordinal) { [""] = "" };
        bool Bind(string from, string to)
        {
            if (!native.Directories.Any(n => n.Path.Equals(from, StringComparison.OrdinalIgnoreCase)) || !dirs.Contains(to) ||
                forward.TryGetValue(from, out var old) && old != to || reverse.TryGetValue(to, out var prior) && !prior.Equals(from, StringComparison.OrdinalIgnoreCase)) return false;
            forward[from] = to; reverse[to] = from; return true;
        }
        var stamps = new List<string>();
        foreach (var file in native.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!matches.TryGetValue(file.Entry.Path, out var match) || match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                match.GeneratedPayload is not null || string.IsNullOrWhiteSpace(match.SourceRelativePath) ||
                !DicLogImportService.MatchedJolietPathCanBeUsed(match.SourceRelativePath, file.Entry.IsoOriginalPath ?? file.Entry.Path, match.MatchMethod, false) ||
                !byNative.TryGetValue(match.Entry.Path, out var own) || own.Extent != match.Entry.ExtentLba || own.Length != match.Entry.DataLength) return null;
            string relative = match.SourceRelativePath.Replace('\\', '/');
            if (!files.TryGetValue(relative, out var actual) || !actual.FullName.Equals(Path.GetFullPath(match.SourcePath), StringComparison.OrdinalIgnoreCase) ||
                !DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, actual.FullName)).Replace('\\', '/').Equals(relative, StringComparison.Ordinal) ||
                actual.Length != file.Length || actual.LastWriteTimeUtc != file.Time.UtcDateTime || !sourceMatches.TryAdd(relative, match)) return null;
            nativeNames.Add(file.Path, relative);
            string[] a = file.Path.Split('/'), b = relative.Split('/'); if (a.Length != b.Length) return null;
            for (int n = 1; n < a.Length; n++) if (!Bind(string.Join('/', a.Take(n)), string.Join('/', b.Take(n)))) return null;
            string digest = "";
            if (!string.IsNullOrWhiteSpace(file.Entry.Sha1) && !file.Entry.Sha1WasInferredFromZeroLength)
            {
                await using var input = new FileStream(actual.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                digest = Convert.ToHexString(await SHA1.HashDataAsync(input, token));
                if (!digest.Equals(file.Entry.Sha1, StringComparison.OrdinalIgnoreCase)) return null;
            }
            stamps.Add(file.Path + "\t" + relative + "\t" + actual.Length + "\t" + actual.LastWriteTimeUtc.Ticks + "\t" + digest);
        }
        // Empty folders require a unique full-width source projection beneath an
        // independently mapped parent; opaque aliases never manufacture an edge.
        foreach (var node in native.Directories)
        {
            if (forward.ContainsKey(node.Path)) continue;
            if (!forward.TryGetValue(node.Parent, out var parent)) return null;
            var choices = dirs.Where(d => d != "" && Parent(d) == parent && !reverse.ContainsKey(d) &&
                SkeletonResurrectionService.EvidenceJolietPathProjectsToIsoPath(d, node.Path, true, null, false)).ToArray();
            if (choices.Length != 1 || !Bind(node.Path, choices[0])) return null;
        }
        if (forward.Count != native.Directories.Count || reverse.Count != dirs.Count || sourceMatches.Count != files.Count ||
            native.Directories.Any(n => n.Path != "" && (!forward.TryGetValue(n.Parent, out var p) || Parent(forward[n.Path]) != p))) return null;
        string stamp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', stamps.Order(StringComparer.Ordinal)) + "\nDIRS\n" + string.Join('\n', dirs.Order(StringComparer.Ordinal)))));
        return new(forward, sourceMatches, nativeNames, dirs.Order(StringComparer.Ordinal).ToArray(), stamp);
    }

    private static NamespaceView? ReadNamespace(SkeletonInspectionResult inspection, NativeEvidence native, SourceEvidence sources,
        IReadOnlyList<ImageBytePatch> patches, CancellationToken token)
        => DicJolietNativeNamespace.ReadNamespace(inspection, native, sources.Directories, sources.Files,
            patches, token, extended: false);

    private static string[] NativeOrder(NativeEvidence native, SourceEvidence sources, string primary)
    {
        return native.PrimaryRecords[primary].Skip(2).Select(r =>
        {
            string name = Encoding.ASCII.GetString(r, 33, r[32]); string path = primary == "" ? name : primary + "/" + name;
            return (r[25] & 2) != 0 ? Leaf(sources.Parents[path]) : Leaf(sources.NativeFiles[path]);
        }).ToArray();
    }
    private static string[] VisibleOrder(List<byte[]> rows, bool versions) => rows.Skip(2).Select(r =>
    { string n = Encoding.BigEndianUnicode.GetString(r, 33, r[32]); return (r[25] & 2) == 0 && versions ? n[..^2] : n; }).ToArray();
    private static bool HasNativeOrderInversion(NativeEvidence native, SourceEvidence sources, NamespaceView view) =>
        native.Directories.Any(d => !NativeOrder(native, sources, d.Path).SequenceEqual(VisibleOrder(view.Records[sources.Parents[d.Path]], view.Versions), StringComparer.Ordinal));

    private static bool HasExpectedNativeOrderAndDepthFirst(NativeEvidence native, SourceEvidence sources, NamespaceView after)
    {
        foreach (var node in native.Directories) if (!NativeOrder(native, sources, node.Path).SequenceEqual(VisibleOrder(after.Records[sources.Parents[node.Path]], false), StringComparer.Ordinal)) return false;
        var bySource = after.Nodes.ToDictionary(n => n.Path, StringComparer.Ordinal); long cursor = after.Nodes[0].Extent; bool okay = true;
        void Visit(string primary)
        {
            string path = sources.Parents[primary]; if (bySource[path].Extent != cursor) { okay = false; return; }
            cursor += after.Bodies[path].Length / 2048;
            foreach (var r in native.PrimaryRecords[primary].Skip(2).Where(r => (r[25] & 2) != 0))
            { string name = Encoding.ASCII.GetString(r, 33, r[32]); Visit(primary == "" ? name : primary + "/" + name); }
        }
        Visit(""); return okay && cursor == after.Cells.Max() + 1;
    }

    internal static byte[]? NormalizeRecord(byte[] record, bool versions)
    {
        if (record.Length < 34 || record[0] != record.Length || 33 + record[32] > record.Length) return null;
        var copy = record.ToArray(); bool directory = (copy[25] & 2) != 0;
        if (!directory && versions)
        {
            int n = copy[32]; if (n < 4 || (n & 1) != 0 || !copy.AsSpan(33 + n - 4, 4).SequenceEqual(new byte[] { 0, 59, 0, 49 })) return null;
            var normalized = new byte[copy.Length - 4]; copy.AsSpan(0, 33 + n - 4).CopyTo(normalized); copy.AsSpan(33 + n).CopyTo(normalized.AsSpan(33 + n - 4));
            normalized[0] -= 4; normalized[32] -= 4; copy = normalized;
        }
        if (directory) copy.AsSpan(2, 8).Clear(); return copy;
    }
    private static bool SameLogicalRecords(NamespaceView before, NamespaceView after)
    {
        if (!before.Cells.SetEquals(after.Cells) || !before.TableCells.SetEquals(after.TableCells) || before.Records.Count != after.Records.Count) return false;
        foreach (var p in before.Records)
        {
            if (!after.Records.TryGetValue(p.Key, out var rows)) return false;
            var a = p.Value.Select(r => NormalizeRecord(r, before.Versions)).ToArray(); var b = rows.Select(r => NormalizeRecord(r, false)).ToArray();
            if (a.Any(r => r is null) || b.Any(r => r is null) || !a.Select(r => Convert.ToHexString(r!)).Order(StringComparer.Ordinal).SequenceEqual(b.Select(r => Convert.ToHexString(r!)).Order(StringComparer.Ordinal), StringComparer.Ordinal)) return false;
        }
        return true;
    }
}
