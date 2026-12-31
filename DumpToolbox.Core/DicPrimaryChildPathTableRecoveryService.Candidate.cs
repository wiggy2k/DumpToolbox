using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class DicPrimaryChildPathTableRecoveryService
{
    private sealed class Node(uint lba)
    {
        internal uint Lba = lba;
        internal readonly List<(uint Lba, byte[] Name)> Children = [];
        internal readonly List<(uint Lba, uint Length)> Files = [];
    }

    private static IReadOnlyList<ImageBytePatch>? BuildTableCandidate(SkeletonInspectionResult inspection, string path, CancellationToken token)
    {
        Dictionary<uint, Node>? Read(bool supplementary)
        {
            var nodes = new Dictionary<uint, Node>(); bool valid = true;
            bool complete = Visit(path, (parent, row) =>
            {
                if (row[1] != 0 || row[32] == 0) { valid = false; return; }
                if (!nodes.TryGetValue((uint)parent, out var node)) nodes[(uint)parent] = node = new((uint)parent);
                uint start = BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(2)), length = BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(10));
                if (start != BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(6)) || length != BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(14))) { valid = false; return; }
                if ((row[25] & 2) == 0) node.Files.Add((start, length));
                else if (!(row[32] == 1 && row[33] < 2)) node.Children.Add((start, row.AsSpan(33, row[32]).ToArray()));
            }, token, supplementary);
            return complete && valid && nodes.Count > 1 ? nodes : null;
        }
        var primary = Read(false); var supplementary = Read(true);
        if (primary is null || supplementary is null || primary.Count != supplementary.Count) return null;
        string? Stamp(Dictionary<uint, Node> nodes, uint root)
        {
            var queue = new Queue<uint>(); queue.Enqueue(root); var seen = new HashSet<uint>(); var files = new List<(uint Lba, uint Length)>();
            while (queue.TryDequeue(out uint at))
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Add(at) || !nodes.TryGetValue(at, out var node)) return null;
                files.AddRange(node.Files); foreach (var child in node.Children) queue.Enqueue(child.Lba);
            }
            return files.Count == 0 ? null : string.Join(';', files.OrderBy(f => f.Lba).ThenBy(f => f.Length).Select(f => f.Lba + ":" + f.Length));
        }
        var observed = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var node in supplementary.Values)
        {
            string? stamp = Stamp(supplementary, node.Lba);
            if (stamp is null || !observed.TryAdd(stamp, node.Lba)) return null;
        }
        var correspondence = new Dictionary<uint, uint>();
        foreach (var node in primary.Values)
        {
            string? stamp = Stamp(primary, node.Lba);
            if (stamp is null || !observed.TryGetValue(stamp, out uint paired) || correspondence.Values.Contains(paired)) return null;
            correspondence[node.Lba] = paired;
        }
        uint root = primary.Keys.First(), sourceRoot = supplementary.Keys.First();
        if (correspondence[root] != sourceRoot) return null;
        var order = new List<uint>(); var pending = new Queue<uint>(); pending.Enqueue(root);
        while (pending.TryDequeue(out uint at))
        {
            if (order.Contains(correspondence[at])) return null;
            order.Add(correspondence[at]); foreach (var child in primary[at].Children) pending.Enqueue(child.Lba);
        }
        if (order.Count != supplementary.Count) return null;
        var owners = new Dictionary<uint, (uint Parent, byte[] Name)> { [sourceRoot] = (sourceRoot, [0]) };
        foreach (var node in supplementary.Values) foreach (var child in node.Children)
            if (!owners.TryAdd(child.Lba, (node.Lba, child.Name))) return null;
        var numbers = order.Select((at, index) => (at, number: index + 1)).ToDictionary(p => p.at, p => p.number);
        byte[] Table(bool big)
        {
            using var table = new MemoryStream();
            foreach (uint at in order)
            {
                var owner = owners[at]; var row = new byte[8 + owner.Name.Length + (owner.Name.Length & 1)]; row[0] = checked((byte)owner.Name.Length);
                if (big) { BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(2), at); BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(6), checked((ushort)numbers[owner.Parent])); }
                else { BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(2), at); BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(6), checked((ushort)numbers[owner.Parent])); }
                owner.Name.CopyTo(row, 8); table.Write(row);
            }
            return table.ToArray();
        }
        using var input = File.OpenRead(path); var patches = new List<ImageBytePatch>();
        for (long lba = 16; lba < 64; lba++)
        {
            var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
            int u = frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
            if (u < 0 || !frame.AsSpan(u + 1, 5).SequenceEqual("CD001"u8)) return null;
            if (frame[u] == 255) break;
            if (frame[u] != 2) continue;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(u + 132));
            foreach (bool big in new[] { false, true })
            {
                byte[] table = Table(big); if (table.Length != length) return null;
                foreach (int position in big ? new[] { 148, 152 } : new[] { 140, 144 })
                {
                    uint start = big ? BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(u + position)) : BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(u + position));
                    if (start == 0) continue;
                    if (start + (table.Length + 2047L) / 2048 > inspection.SectorCount) return null;
                    for (int at = 0; at < table.Length; at += 2048)
                    {
                        token.ThrowIfCancellationRequested(); long cell = start + at / 2048; var before = new byte[2352]; input.Position = cell * 2352; input.ReadExactly(before);
                        var after = (byte[])before.Clone(); int user = before[15] == 1 ? 16 : before[15] == 2 && (before[18] & 32) == 0 ? 24 : -1;
                        if (user < 0) return null;
                        table.AsSpan(at, Math.Min(2048, table.Length - at)).CopyTo(after.AsSpan(user));
                        SkeletonResurrectionService.RebuildForm1ProtectionFields(after, inspection.DicMode2Form1QFaultLbas?.Contains(cell) == true);
                        if (!before.AsSpan().SequenceEqual(after)) patches.Add(new(cell * 2352, before, after));
                    }
                }
            }
            break;
        }
        var groups = patches.GroupBy(p => p.Offset).ToArray();
        if (groups.Any(g => g.Any(p => !p.Replacement.AsSpan().SequenceEqual(g.First().Replacement)))) return null;
        return groups.Select(g => g.First()).ToArray();
    }
}
