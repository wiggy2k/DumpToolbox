using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

internal sealed partial class DicJolietNativeNamespace
{
    // A complete fixed translation is anchored by both native descriptor roots.
    // This cheap gate uses only canonical metadata; source bodies are checked
    // once the declared table order actually distinguishes the candidate.
    private static Dictionary<string, string>? PairedNativeOrder(SkeletonInspectionResult inspection, NativeEvidence native, CancellationToken token, bool requireOrderInversion = true)
    {
        long delta = (long)Le(native.Svd, 158) - Le(native.Pvd, 158); if (delta <= 0) return null;
        using var raw = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[]? R(long lba) => Payload(raw, inspection.SectorCount, lba, token);
        var bytes = ReadTable(Le(native.Svd, 140), Le(native.Svd, 132), R);
        var nodes = bytes is null ? null : ParseTable(bytes, false, true);
        if (nodes is null || nodes.Count != native.Directories.Count) return null;
        var mapped = new Dictionary<string, string>(StringComparer.Ordinal); var reversed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var primary in native.Directories)
        {
            var choices = nodes.Where(n => n.Extent == primary.Extent + delta).ToArray();
            if (choices.Length != 1 || !reversed.Add(choices[0].Path) || primary.Path != "" &&
                (!mapped.TryGetValue(primary.Parent, out var parent) || choices[0].Parent != parent)) return null;
            mapped.Add(primary.Path, choices[0].Path);
        }
        return requireOrderInversion && nodes.Select(n => n.Path).SequenceEqual(native.Directories.Select(n => mapped[n.Path]), StringComparer.Ordinal) ? null : mapped;
    }

    private static byte[]? NativeRecordBody(NativeEvidence native, SourceEvidence source, DirectoryNode node, List<byte[]> rows, byte[] original, bool versions = true, IComparer<string>? controlComparer = null, bool extended = false)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal); int rank = 0;
        foreach (var record in native.PrimaryRecords[node.Path].Skip(2))
        {
            string name = (extended ? Encoding.Latin1 : Encoding.ASCII).GetString(record, 33, record[32]); string path = Normalize(node.Path == "" ? name : node.Path + "/" + name);
            bool directory = (record[25] & 2) != 0;
            string? relative = directory ? source.Parents.GetValueOrDefault(path) : source.NativeFiles.GetValueOrDefault(path);
            if (relative is null || !ranks.TryAdd(Leaf(relative) + (directory || !versions ? "" : ";1"), rank++)) return null;
        }
        string Name(byte[] row) => Encoding.BigEndianUnicode.GetString(row, 33, row[32]);
        if (rows.Count - 2 != ranks.Count || rows.Skip(2).Any(r => !ranks.ContainsKey(Name(r))) ||
            !rows.Skip(2).Select(Name).SequenceEqual(rows.Skip(2).Select(Name).Order(controlComparer ?? StringComparer.OrdinalIgnoreCase))) return null;
        var ordered = rows.Take(2).Concat(rows.Skip(2).OrderBy(r => ranks[Name(r)])).ToArray(); byte[]? chosen = null;
        foreach (bool reserve in new[] { false, true })
        {
            var control = PackRecords(rows, original.Length, reserve);
            if (control is null || !control.AsSpan().SequenceEqual(original)) continue;
            var next = PackRecords(ordered, original.Length, reserve);
            if (next is null || chosen is not null && !chosen.AsSpan().SequenceEqual(next)) return null;
            chosen = next;
        }
        return chosen;
    }

    private static byte[]? NativeSequenceTable(TableCopy copy, DirectoryNode[] sequence)
    {
        var result = new byte[copy.Bytes.Length]; copy.Bytes.AsSpan(0, 10).CopyTo(result);
        var numbering = sequence.Select((n, k) => (n.Path, Number: checked((ushort)(k + 1)))).ToDictionary(p => p.Path, p => p.Number, StringComparer.Ordinal);
        int at = 10;
        foreach (var node in sequence.Skip(1))
        {
            var name = Encoding.BigEndianUnicode.GetBytes(node.Name); int count = 8 + name.Length;
            if (name.Length is 0 or > 255 || at + count > result.Length || !numbering.TryGetValue(node.Parent, out ushort parent)) return null;
            result[at] = (byte)name.Length;
            if (copy.Big) { BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(at + 2), node.Extent); BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(at + 6), parent); }
            else { BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at + 2), node.Extent); BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(at + 6), parent); }
            name.CopyTo(result, at + 8); at += count;
        }
        return at == result.Length ? result : null;
    }
}
