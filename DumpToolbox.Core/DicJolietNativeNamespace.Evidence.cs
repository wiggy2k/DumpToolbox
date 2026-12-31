using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

using DumpToolbox.Core;
namespace DumpToolbox.Core;

internal sealed partial class DicJolietNativeNamespace
{
    private sealed record SourceEvidence(IReadOnlyDictionary<string, string> Parents,
        IReadOnlyDictionary<string, SkeletonSourceMatch> Files, IReadOnlyDictionary<string, string> NativeFiles, string[] Directories, string Stamp);
    internal sealed record TableCopy(uint Lba, bool Big, byte[] Bytes, byte[][] Pages);
    internal sealed record NamespaceView(IReadOnlyList<DirectoryNode> Nodes, IReadOnlyDictionary<string, List<byte[]>> Records,
        IReadOnlyDictionary<string, byte[]> Bodies, HashSet<long> Cells, HashSet<long> TableCells, IReadOnlyList<TableCopy> Copies, bool Versions);

    internal static bool NoLinks(string root)
    {
        for (var info = new DirectoryInfo(Path.GetFullPath(root)); info is not null; info = info.Parent)
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static async Task<SourceEvidence?> ObserveSources(SkeletonInspectionResult inspection, NativeEvidence native,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string directory, CancellationToken token, bool extended = false,
        bool nativeCp932Aliases = false)
    {
        string root = Path.GetFullPath(directory); if (!NoLinks(root)) return null;
        var pending = new Stack<string>(); pending.Push(root); var dirs = new HashSet<string>(StringComparer.Ordinal) { "" };
        var files = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase); var decoded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" }; int nodes = 0;
        while (pending.TryPop(out var parent)) foreach (string path in Directory.EnumerateFileSystemEntries(parent))
            {
                token.ThrowIfCancellationRequested(); string relative = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, path)).Replace('\\', '/');
                var attributes = File.GetAttributes(path);
                if (++nodes > 100000 || relative.Split('/').Length > 64 || !relative.Split('/').All(p => SafeComponent(p, extended) && !p.Contains(';')) ||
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
        await using var baselineImage = new FileStream(inspection.EffectiveSkeletonPath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var sourceBlock = new byte[2048]; var frame = new byte[2352];
        foreach (var file in native.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!matches.TryGetValue(file.Entry.Path, out var match) || match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                match.GeneratedPayload is not null || string.IsNullOrWhiteSpace(match.SourceRelativePath) ||
                (!DicLogImportService.MatchedJolietPathCanBeUsed(match.SourceRelativePath, file.Entry.IsoOriginalPath ?? file.Entry.Path, match.MatchMethod, false) &&
                    !(nativeCp932Aliases && Cp932AliasPathCloses(match.SourceRelativePath, file.Entry.IsoOriginalPath ?? file.Entry.Path, out _))) ||
                !byNative.TryGetValue(match.Entry.Path, out var own) || own.Extent != match.Entry.ExtentLba || own.Length != match.Entry.DataLength) return null;
            string relative = match.SourceRelativePath.Replace('\\', '/');
            if (!files.TryGetValue(relative, out var actual) || !actual.FullName.Equals(Path.GetFullPath(match.SourcePath), StringComparison.OrdinalIgnoreCase) ||
                !DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, actual.FullName)).Replace('\\', '/').Equals(relative, StringComparison.Ordinal) ||
                actual.Length != file.Length || actual.LastWriteTimeUtc != file.Time.UtcDateTime || !sourceMatches.TryAdd(relative, match)) return null;
            nativeNames.Add(file.Path, relative);
            string[] a = file.Path.Split('/'), b = relative.Split('/'); if (a.Length != b.Length) return null;
            for (int n = 1; n < a.Length; n++) if (!Bind(string.Join('/', a.Take(n)), string.Join('/', b.Take(n)))) return null;
            string digest;
            {
                await using var input = new FileStream(actual.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                baselineImage.Position = file.Extent * 2352L;
                for (long offset = 0; offset < file.Length; offset += 2048)
                {
                    token.ThrowIfCancellationRequested(); int count = (int)Math.Min(2048, file.Length - offset);
                    await input.ReadExactlyAsync(sourceBlock.AsMemory(0, count), token);
                    await baselineImage.ReadExactlyAsync(frame, token);
                    int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
                    if (user < 0 || !sourceBlock.AsSpan(0, count).SequenceEqual(frame.AsSpan(user, count))) return null;
                    sha256.AppendData(sourceBlock, 0, count); sha1.AppendData(sourceBlock, 0, count);
                }
                if (input.Length != file.Length) return null;
                digest = Convert.ToHexString(sha256.GetHashAndReset());
                string sourceSha1 = Convert.ToHexString(sha1.GetHashAndReset());
                if (!string.IsNullOrWhiteSpace(file.Entry.Sha1) && !file.Entry.Sha1WasInferredFromZeroLength &&
                    !sourceSha1.Equals(file.Entry.Sha1, StringComparison.OrdinalIgnoreCase)) return null;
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
        IReadOnlyList<ImageBytePatch> patches, CancellationToken token, bool allowRootPadding = false, bool extended = false)
        => ReadNamespace(inspection, native, sources.Directories, sources.Files, patches, token, allowRootPadding, extended);

    internal static NamespaceView? ReadNamespace(SkeletonInspectionResult inspection, NativeEvidence native,
        string[] directories, IReadOnlyDictionary<string, SkeletonSourceMatch> files,
        IReadOnlyList<ImageBytePatch> patches, CancellationToken token, bool allowRootPadding = false, bool extended = false)
    {
        if (patches.Count > SectorBudget || patches.Any(p => p.Offset < 0 || p.Offset % 2352 != 0 || p.Original.Length != 2352 || p.Replacement.Length != 2352) ||
            patches.Select(p => p.Offset).Distinct().Count() != patches.Count) return null;
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath); var overlay = patches.ToDictionary(p => p.Offset);
        byte[]? R(long lba) => Payload(input, inspection.SectorCount, lba, token, overlay);
        var copies = new List<TableCopy>(); var seenCopies = new HashSet<(uint, bool)>(); var tables = new HashSet<long>(); List<DirectoryNode>? nodes = null;
        foreach ((int field, bool big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            uint start = big ? BinaryPrimitives.ReadUInt32BigEndian(native.Svd.AsSpan(field)) : Le(native.Svd, field);
            if (start == 0 || !seenCopies.Add((start, big))) continue;
            var bytes = ReadTable(start, Le(native.Svd, 132), R); var parsed = bytes is null ? null : ParseTable(bytes, big, true, allowRootPadding, extended);
            if (parsed is null || nodes is not null && !nodes.SequenceEqual(parsed)) return null; nodes ??= parsed;
            var pages = new List<byte[]>(); for (long l = start; l < start + (bytes!.Length + 2047L) / 2048; l++)
            { if (!tables.Add(l) || R(l) is not byte[] page) return null; pages.Add(page); }
            copies.Add(new(start, big, bytes!, pages.ToArray()));
        }
        if (nodes is null || !copies.Any(c => c.Big) || !copies.Any(c => !c.Big) || nodes.Count != directories.Length ||
            nodes[0].Extent != Le(native.Svd, 158) || !nodes.Select(n => n.Path).ToHashSet(StringComparer.Ordinal).SetEquals(directories)) return null;
        var byPath = nodes.ToDictionary(n => n.Path, StringComparer.Ordinal); var nativeFiles = native.Files.ToDictionary(f => f.Entry.Path, StringComparer.OrdinalIgnoreCase);
        var records = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal); var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var seenFiles = new HashSet<string>(StringComparer.Ordinal); var cells = new HashSet<long>(); var versions = new HashSet<bool>(); int budget = 0;
        foreach (var node in nodes)
        {
            var body = ReadDirectory(node.Extent, R, ref budget); var rows = body is null ? null : Records(body); if (rows is null || budget > SectorBudget) return null;
            if (Le(rows[1], 2) != byPath[node.Parent].Extent || rows.Take(2).Any(r => r[25] != 2) || node.Path == "" && Le(rows[0], 10) != Le(native.Svd, 166)) return null;
            var children = nodes.Where(n => n.Path != "" && n.Parent == node.Path).ToDictionary(n => n.Name, StringComparer.Ordinal);
            foreach (var row in rows.Skip(2))
            {
                int n = row[32]; if ((n & 1) != 0 || row[1] != 0 || row[26] != 0 || row[27] != 0) return null;
                string name = Encoding.BigEndianUnicode.GetString(row, 33, n); if (!SafeComponent(name, extended)) return null;
                if ((row[25] & 2) != 0) { if (!children.Remove(name, out var child) || child.Extent != Le(row, 2) || row[25] != 2) return null; continue; }
                bool version = name.EndsWith(";1", StringComparison.Ordinal); if (name.Contains(';') && !version) return null;
                string relative = (node.Path == "" ? "" : node.Path + "/") + (version ? name[..^2] : name);
                if (!seenFiles.Add(relative) || !files.TryGetValue(relative, out var match)) return null;
                var file = nativeFiles[match.Entry.Path];
                if (Le(row, 2) != file.Extent || Le(row, 10) != file.Length || !row.AsSpan(18, 14).SequenceEqual(file.Record.AsSpan(18, 14))) return null;
                versions.Add(version);
            }
            if (children.Count != 0) return null;
            for (long l = node.Extent; l < node.Extent + body!.Length / 2048; l++) if (!cells.Add(l)) return null;
            records[node.Path] = rows; bodies[node.Path] = body!;
        }
        foreach (var node in nodes)
        {
            if (Le(records[node.Path][1], 10) != Le(records[node.Parent][0], 10)) return null;
            foreach (var row in records[node.Path].Skip(2).Where(r => (r[25] & 2) != 0))
            { string name = Encoding.BigEndianUnicode.GetString(row, 33, row[32]); string path = node.Path == "" ? name : node.Path + "/" + name; if (Le(row, 10) != Le(records[path][0], 10)) return null; }
        }
        if (versions.Count != 1 || seenFiles.Count != files.Count || cells.Overlaps(tables)) return null;
        return new(nodes, records, bodies, cells, tables, copies, versions.Single());
    }

    internal static HashSet<long>? AllowedCells(SkeletonInspectionResult i, NativeEvidence native, NamespaceView view)
    {
        long root = Le(native.Svd, 158); var boundaries = native.Primary.Concat(view.TableCells).Concat(native.Files.Where(f => f.Length > 0).Select(f => (long)f.Extent)).Where(l => l > root).ToArray();
        if (boundaries.Length == 0) return null; long end = boundaries.Min();
        if (end <= root || end - root > SectorBudget || end > Le(native.Svd, 80) || end > Le(native.Pvd, 80)) return null;
        var window = Enumerable.Range(0, (int)(end - root)).Select(n => root + n).ToHashSet(); if (!window.SetEquals(view.Cells)) return null;
        window.UnionWith(view.TableCells);
        return window.Overlaps(native.Primary) || window.Any(l => native.Files.Any(f => f.Length > 0 && l >= f.Extent && l < f.Extent + (f.Length + 2047) / 2048)) ||
            i.Entries.Any(e => e.IsSpecial && e.DataLength > 0 && window.Any(l => l >= e.ExtentLba && l < e.ExtentLba + (e.DataLength + 2047) / 2048)) ? null : window;
    }

    internal static bool SameTablesExceptExtents(NamespaceView before, NamespaceView after)
    {
        if (!before.Nodes.Select(n => n.Path).SequenceEqual(after.Nodes.Select(n => n.Path), StringComparer.Ordinal) || before.Copies.Count != after.Copies.Count) return false;
        var next = after.Nodes.ToDictionary(n => n.Path, StringComparer.Ordinal);
        for (int c = 0; c < before.Copies.Count; c++)
        {
            var old = before.Copies[c]; var candidate = after.Copies[c]; if (old.Lba != candidate.Lba || old.Big != candidate.Big || old.Bytes.Length != candidate.Bytes.Length) return false;
            var expected = old.Pages.SelectMany(p => p).ToArray(); int at = 0;
            foreach (var node in before.Nodes)
            { if (old.Big) BinaryPrimitives.WriteUInt32BigEndian(expected.AsSpan(at + 2), next[node.Path].Extent); else BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(at + 2), next[node.Path].Extent); at += 8 + expected[at] + (expected[at] & 1); }
            if (!expected.AsSpan().SequenceEqual(candidate.Pages.SelectMany(p => p).ToArray())) return false;
        }
        return true;
    }
    internal static string NamespaceStamp(NamespaceView view)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var pair in view.Bodies.OrderBy(p => p.Key, StringComparer.Ordinal)) { hash.AppendData(Encoding.UTF8.GetBytes(pair.Key)); hash.AppendData(pair.Value); }
        foreach (var table in view.Copies) foreach (var page in table.Pages) hash.AppendData(page);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}




