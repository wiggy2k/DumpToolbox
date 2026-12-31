using static DumpToolbox.Core.DicJolietNativeNamespace;
using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

public sealed partial class DicForwardIsoAliasRecoveryService
{
    private sealed record NamespaceView(IReadOnlyList<DirectoryNode> Nodes, IReadOnlyDictionary<string, List<byte[]>> Records,
        IReadOnlyDictionary<string, byte[]> Bodies, HashSet<long> DirectoryCells, HashSet<long> TableCells, bool Versions);

    private static NamespaceView? ReadNamespace(SkeletonInspectionResult inspection, NativeEvidence native, SourcePlan plan,
        IReadOnlyList<ImageBytePatch> patches, CancellationToken token)
    {
        if (patches.Any(p => p.Offset < 0 || p.Offset % 2352 != 0 || p.Original.Length != 2352 || p.Replacement.Length != 2352) || patches.Select(p => p.Offset).Distinct().Count() != patches.Count) return null;
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath); var overlay = patches.ToDictionary(p => p.Offset);
        byte[]? R(long lba) => Payload(input, inspection.SectorCount, lba, token, overlay);
        var svd = native.Svd; List<DirectoryNode>? nodes = null; var tables = new HashSet<long>();
        bool little = false, bigEndian = false;
        foreach ((int field, bool big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            uint start = big ? BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(field)) : Le(svd, field); if (start == 0) continue;
            var bytes = ReadTable(start, Le(svd, 132), R); var parsed = bytes is null ? null : ParseTable(bytes, big, true);
            if (parsed is null || nodes is not null && !nodes.SequenceEqual(parsed)) return null;
            nodes ??= parsed; little |= !big; bigEndian |= big;
            for (long lba = start; lba < start + (bytes!.Length + 2047L) / 2048; lba++) if (!tables.Add(lba)) return null;
        }
        if (!little || !bigEndian || nodes is null || nodes.Count != plan.Tree.Directories.Length || nodes[0].Extent != Le(svd, 158) ||
            !nodes.Select(n => n.Path).ToHashSet(StringComparer.Ordinal).SetEquals(plan.Tree.Directories)) return null;
        var byPath = nodes.ToDictionary(n => n.Path, StringComparer.Ordinal);
        var sourceFiles = plan.Matches.Values.ToDictionary(m => m.SourceRelativePath!, StringComparer.Ordinal);
        var nativeFiles = native.Files.ToDictionary(n => n.Entry.Path, StringComparer.OrdinalIgnoreCase);
        var logicalRecords = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal); var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var cells = new HashSet<long>(); var policies = new HashSet<bool>(); var seenFiles = new HashSet<string>(StringComparer.Ordinal); int budget = 0;
        foreach (var node in nodes)
        {
            var body = ReadDirectory(node.Extent, R, ref budget); var records = body is null ? null : Records(body); if (records is null) return null;
            if (Le(records[1], 2) != byPath[node.Parent].Extent || Le(records[1], 10) == 0 || records.Take(2).Any(r => r[25] != 2) ||
                node.Path == "" && Le(records[0], 10) != Le(svd, 166)) return null;
            var children = nodes.Where(n => n.Path != "" && n.Parent == node.Path).ToDictionary(n => n.Name, StringComparer.Ordinal);
            foreach (var record in records.Skip(2))
            {
                int id = record[32]; if ((id & 1) != 0 || record[1] != 0 || record[26] != 0 || record[27] != 0) return null;
                string name = Encoding.BigEndianUnicode.GetString(record, 33, id);
                if (!((record[25] & 2) != 0 ? SafeComponent(name) : SafeSourceFileComponent(name))) return null;
                if ((record[25] & 2) != 0)
                { if (!children.Remove(name, out var child) || child.Extent != Le(record, 2) || record[25] != 2) return null; continue; }
                string joined = node.Path == "" ? name : node.Path + "/" + name;
                bool version = joined.EndsWith(";1", StringComparison.Ordinal);
                // Determine a uniform version convention from exact live source
                // names, never from expected/reference directory records.
                bool literal = sourceFiles.ContainsKey(joined), suffixed = version && sourceFiles.ContainsKey(joined[..^2]);
                if (literal == suffixed) return null;
                string path = suffixed ? joined[..^2] : joined; policies.Add(suffixed);
                if (!seenFiles.Add(path) || !sourceFiles.TryGetValue(path, out var match)) return null;
                var original = nativeFiles[match.Entry.Path];
                if (Le(record, 2) != original.Extent || Le(record, 10) != original.Length || record[25] != original.Record[25] ||
                    !record.AsSpan(18, 14).SequenceEqual(original.Record.AsSpan(18, 14))) return null;
            }
            if (children.Count != 0) return null;
            for (long lba = node.Extent; lba < node.Extent + body!.Length / 2048; lba++) if (!cells.Add(lba)) return null;
            logicalRecords[node.Path] = records; bodies[node.Path] = body;
        }
        foreach (var node in nodes)
        {
            if (Le(logicalRecords[node.Path][1], 10) != Le(logicalRecords[node.Parent][0], 10)) return null;
            foreach (var row in logicalRecords[node.Path].Skip(2).Where(r => (r[25] & 2) != 0))
            {
                string name = Encoding.BigEndianUnicode.GetString(row, 33, row[32]); string child = node.Path == "" ? name : node.Path + "/" + name;
                if (Le(row, 10) != Le(logicalRecords[child][0], 10)) return null;
            }
        }
        if (seenFiles.Count != sourceFiles.Count || policies.Count != 1 || cells.Overlaps(tables)) return null;
        return new(nodes, logicalRecords, bodies, cells, tables, policies.Single());
    }

    private static HashSet<long>? AllowedMetadata(SkeletonInspectionResult inspection, NativeEvidence native, NamespaceView control)
    {
        long root = Le(native.Svd, 158);
        var boundaries = native.Primary.Concat(native.Descriptors).Concat(control.TableCells)
            .Concat(native.Files.Where(f => f.Length > 0).Select(f => (long)f.Extent)).Where(l => l > root).ToArray();
        if (boundaries.Length == 0) return null; long end = boundaries.Min();
        if (root < 19 || end <= root || end - root > 16384 || end > inspection.SectorCount || end > Le(native.Pvd, 80) || end > Le(native.Svd, 80)) return null;
        var window = Enumerable.Range(0, checked((int)(end - root))).Select(n => root + n).ToHashSet();
        if (!window.SetEquals(control.DirectoryCells)) return null;
        window.UnionWith(control.TableCells);
        if (window.Overlaps(native.Primary) || window.Overlaps(native.Descriptors) || window.Any(l => native.Files.Any(f => f.Length > 0 && l >= f.Extent && l < f.Extent + (f.Length + 2047) / 2048)) ||
            inspection.Entries.Any(e => e.IsSpecial && e.DataLength > 0 && window.Any(l => l >= e.ExtentLba && l < e.ExtentLba + (e.DataLength + 2047) / 2048))) return null;
        return window;
    }

    private static string RecordIdentity(byte[] record)
    {
        var bytes = (byte[])record.Clone(); if ((bytes[25] & 2) != 0) bytes.AsSpan(2, 8).Clear();
        return Convert.ToHexString(bytes);
    }

    private static bool PreservesLogicalRecords(NamespaceView control, NamespaceView candidate)
    {
        if (control.Versions != candidate.Versions || !control.DirectoryCells.SetEquals(candidate.DirectoryCells) || !control.TableCells.SetEquals(candidate.TableCells) || control.Records.Count != candidate.Records.Count) return false;
        foreach (var pair in control.Records)
        {
            if (!candidate.Records.TryGetValue(pair.Key, out var after) || Le(pair.Value[0], 10) != Le(after[0], 10) ||
                !SameLogicalRecordBody(control.Bodies[pair.Key], candidate.Bodies[pair.Key])) return false;
        }
        // Parse/ReadNamespace already checked all self, parent, child and file
        // addresses against the complete candidate tables and native payloads.
        return true;
    }

    private static bool ValidateMetadataPatches(SkeletonInspectionResult inspection, NativeEvidence native,
        IReadOnlySet<long> allowed, IReadOnlyList<ImageBytePatch> patches)
        => patches.Count <= 16384 && !patches.Any(p => UnsupportedRawRecipes(inspection).Contains(p.Offset / 2352)) && patches.All(p =>
            DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(inspection, p, allowed, native.Primary, native.Known));

    private static bool IsSensitiveDepthFirst(SourcePlan plan, NamespaceView before, NamespaceView after)
    {
        var children = plan.Tree.Directories.Where(p => p != "").GroupBy(Parent, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(Leaf, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        var bfs = new List<string> { "" }; for (int n = 0; n < bfs.Count; n++) bfs.AddRange(children.GetValueOrDefault(bfs[n], []));
        if (!after.Nodes.Select(n => n.Path).SequenceEqual(bfs, StringComparer.Ordinal)) return false;
        var byPath = after.Nodes.ToDictionary(n => n.Path, StringComparer.Ordinal); long cursor = after.Nodes[0].Extent;
        bool valid = true;
        void Visit(string path)
        {
            if (!valid || byPath[path].Extent != cursor) { valid = false; return; }
            cursor += after.Bodies[path].Length / 2048;
            foreach (string child in children.GetValueOrDefault(path, [])) Visit(child);
        }
        Visit(""); if (!valid || cursor != after.DirectoryCells.Max() + 1) return false;
        foreach (var rows in after.Records.Values)
        {
            var names = rows.Skip(2).Select(r => { string name = Encoding.BigEndianUnicode.GetString(r, 33, r[32]); return (r[25] & 2) == 0 && after.Versions ? name[..^2] : name; }).ToArray();
            if (!names.SequenceEqual(names.Order(StringComparer.Ordinal), StringComparer.Ordinal)) return false;
        }
        return before.Nodes.Any(n => byPath[n.Path].Extent != n.Extent) || before.Records.Any(p =>
            !p.Value.Select(RecordIdentity).SequenceEqual(after.Records[p.Key].Select(RecordIdentity), StringComparer.Ordinal));
    }
}
