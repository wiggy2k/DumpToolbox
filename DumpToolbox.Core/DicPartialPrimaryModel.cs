using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

internal sealed record DicPartialPrimaryPlan(Dictionary<long, byte[]> Missing,
    int CapturedWitnesses, bool ReserveExactFitTerminator);

internal static class DicPartialPrimaryModel
{
    private sealed record DirectoryNode(uint Extent, uint Length, List<byte[]> Records);
    private static uint Le(byte[] b, int n) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(n, 4));
    private static void Both(byte[] b, int n, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(n, 4), value);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(n + 4, 4), value);
    }
    private static bool Dot(byte[] r) => r[32] == 1 && r[33] <= 1;
    private static string Name(byte[] r) => Encoding.BigEndianUnicode.GetString(r, 33, r[32]);

    internal static IReadOnlyList<DicPartialPrimaryPlan> BuildPlans(DicPartialPrimaryEvidence evidence,
        long sectorCount, CancellationToken token)
    {
        var captures = evidence.Captures;
        byte[]? Descriptor(byte type) => captures.OrderBy(p => p.Key).Select(p => p.Value).FirstOrDefault(p =>
            p.Length == 2048 && p[0] == type && p.AsSpan(1, 5).SequenceEqual("CD001"u8) &&
            p[6] == 1 && (type != 2 || p[88] == 0x25 && p[89] == 0x2f && p[90] is 0x40 or 0x43 or 0x45));
        var pvd = Descriptor(1); var svd = Descriptor(2);
        if (pvd is null || svd is null) return [];
        var supplementary = new Dictionary<string, DirectoryNode>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<uint>();
        bool Walk(uint lba, uint length, string path, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 128 || length is 0 or > 1024 * 1024 || length % 2048 != 0 ||
                (long)lba + length / 2048 > sectorCount || supplementary.ContainsKey(path) || !visited.Add(lba)) return false;
            byte[] data = new byte[length];
            for (int n = 0; n < data.Length; n += 2048)
            {
                if (!captures.TryGetValue(lba + n / 2048, out var sector)) return false;
                sector.CopyTo(data, n);
            }
            var records = new List<byte[]>();
            for (int n = 0; n < data.Length;)
            {
                int size = data[n];
                if (size == 0) { n = (n / 2048 + 1) * 2048; continue; }
                if (size < 34 || n + size > data.Length || n % 2048 + size > 2048) return false;
                byte[] r = data.AsSpan(n, size).ToArray();
                if (r[32] == 0 || 33 + r[32] > r.Length || r[1] != 0 || r[26] != 0 || r[27] != 0 ||
                    Le(r, 2) != BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(6, 4)) ||
                    Le(r, 10) != BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(14, 4))) return false;
                records.Add(r); n += size;
            }
            if (records.Count < 2 || !Dot(records[0]) || records[0][33] != 0 ||
                !Dot(records[1]) || records[1][33] != 1) return false;
            supplementary.Add(path, new(lba, length, records));
            foreach (var r in records.Where(r => !Dot(r)))
            {
                if (r[32] % 2 != 0) return false;
                string name = Name(r);
                if (!Regex.IsMatch(name, @"^[A-Za-z0-9_!#$%&'()@^`{}~.-]{1,8}(?:\.[A-Za-z0-9_!#$%&'()@^`{}~-]{1,3})?(?:;1)?$")) return false;
                if ((r[25] & 2) != 0 && !Walk(Le(r, 2), Le(r, 10), path.TrimEnd('/') + "/" + name, depth + 1)) return false;
            }
            return true;
        }
        if (!Walk(Le(svd, 158), Le(svd, 166), "/", 0) || supplementary.Count != evidence.Paths.Count ||
            evidence.Paths.Any(p => !supplementary.ContainsKey(p.Path))) return [];

        var primary = evidence.Paths.ToDictionary(p => p.Path, p => (p.Extent, Length: 0u), StringComparer.OrdinalIgnoreCase);
        if (!primary.ContainsKey("/") || primary["/"].Extent != Le(pvd, 158)) return [];
        primary["/"] = (Le(pvd, 158), Le(pvd, 166));
        foreach (var path in evidence.Paths)
        {
            for (int n = 0; n < 512; n++)
            {
                if (!captures.TryGetValue(path.Extent + n, out var data)) break;
                for (int at = 0; at < 2048;)
                {
                    int size = data[at]; if (size == 0) break;
                    if (size < 34 || at + size > 2048) return [];
                    var r = data.AsSpan(at, size).ToArray();
                    int names = r[32]; if (names == 0 || 33 + names > size) return [];
                    string? child = names == 1 && r[33] == 0 ? path.Path : names == 1 && r[33] == 1 ? null :
                        path.Path.TrimEnd('/') + "/" + Encoding.Latin1.GetString(r, 33, names);
                    if (child is not null && (r[25] & 2) != 0 && primary.TryGetValue(child, out var old))
                    {
                        uint length = Le(r, 10);
                        if (old.Extent != Le(r, 2) || length is 0 or > 1024 * 1024 || length % 2048 != 0 ||
                            (long)old.Extent + length / 2048 > sectorCount || old.Length != 0 && old.Length != length) return [];
                        primary[child] = (old.Extent, length);
                    }
                    at += size;
                }
                if (primary[path.Path].Length > 0 && n + 1 >= primary[path.Path].Length / 2048) break;
            }
        }
        var plans = new List<DicPartialPrimaryPlan>();
        foreach (bool exactFit in new[] { false, true })
        {
            var lengths = primary.ToDictionary(p => p.Key, p => p.Value.Length, StringComparer.OrdinalIgnoreCase);
            byte[] Record(string path, byte[] source)
            {
                bool dot = Dot(source); string name = dot ? "" : Name(source).ToUpperInvariant();
                byte[] id = dot ? [source[33]] : Encoding.ASCII.GetBytes(name);
                byte[] r = new byte[33 + id.Length + ((id.Length & 1) == 0 ? 1 : 0)];
                source.AsSpan(0, 33).CopyTo(r); r[0] = checked((byte)r.Length); r[32] = (byte)id.Length; id.CopyTo(r, 33);
                if ((r[25] & 2) != 0)
                {
                    string child = dot ? source[33] == 0 ? path : path == "/" ? "/" : path[..Math.Max(1, path.LastIndexOf('/'))] :
                        path.TrimEnd('/') + "/" + name;
                    if (!primary.TryGetValue(child, out var geometry)) throw new InvalidDataException("Unmapped primary directory");
                    Both(r, 2, geometry.Extent); Both(r, 10, lengths[child]);
                }
                return r;
            }
            byte[] Pack(string path)
            {
                var bytes = new List<byte>();
                foreach (var original in supplementary[path].Records)
                {
                    byte[] r = Record(path, original); int left = 2048 - bytes.Count % 2048;
                    if (left < r.Length || exactFit && left == r.Length) bytes.AddRange(new byte[left]);
                    bytes.AddRange(r);
                }
                int need = (bytes.Count + 2047) / 2048 * 2048, expected = checked((int)lengths[path]);
                if (expected > 0 && need > expected) throw new InvalidDataException("Original primary directory is too short");
                bytes.AddRange(new byte[Math.Max(need, expected) - bytes.Count]); return bytes.ToArray();
            }
            try
            {
                foreach (var path in evidence.Paths) if (lengths[path.Path] == 0) lengths[path.Path] = (uint)Pack(path.Path).Length;
                var missing = new Dictionary<long, byte[]>(); int witnesses = 0; bool agrees = true;
                var ranges = new List<(long Start, long End)>();
                foreach (var path in evidence.Paths)
                {
                    token.ThrowIfCancellationRequested(); byte[] packed = Pack(path.Path);
                    long end = path.Extent + packed.Length / 2048;
                    if (end > sectorCount || ranges.Any(r => r.Start < end && r.End > path.Extent)) { agrees = false; break; }
                    ranges.Add((path.Extent, end));
                    for (int n = 0; n < packed.Length; n += 2048)
                    {
                        long lba = path.Extent + n / 2048; byte[] data = packed.AsSpan(n, 2048).ToArray();
                        if (captures.TryGetValue(lba, out var known)) { witnesses++; if (!known.AsSpan().SequenceEqual(data)) agrees = false; }
                        else missing.Add(lba, data);
                    }
                }
                if (!agrees || witnesses < 4 || missing.Count == 0) continue;
                foreach (byte[] descriptor in new[] { pvd, svd })
                {
                    uint size = Le(descriptor, 132), little = Le(descriptor, 140), big = BinaryPrimitives.ReadUInt32BigEndian(descriptor.AsSpan(148, 4));
                    if (size == 0 || size > 1024 * 1024) continue;
                    foreach (bool littleSource in new[] { true, false })
                    {
                        uint src = littleSource ? little : big, dst = littleSource ? big : little;
                        int padded = checked((int)((size + 2047) / 2048 * 2048));
                        if (src == 0 || dst == 0 || (long)src + padded / 2048 > sectorCount || (long)dst + padded / 2048 > sectorCount) continue;
                        byte[] data = new byte[padded]; bool all = true;
                        for (int n = 0; n < padded; n += 2048) { if (!captures.TryGetValue(src + n / 2048, out var b)) { all = false; break; } b.CopyTo(data, n); }
                        if (!all) continue;
                        byte[] converted = data.ToArray();
                        for (int at = 0; at < size;)
                        {
                            int length = data[at]; if (length == 0 || at + 8 + length > size) { all = false; break; }
                            Array.Reverse(converted, at + 2, 4); Array.Reverse(converted, at + 6, 2); at += 8 + length + (length & 1);
                        }
                        if (!all) continue;
                        for (int n = 0; n < padded; n += 2048) if (!captures.ContainsKey(dst + n / 2048))
                        {
                            long lba = dst + n / 2048; byte[] dataPart = converted.AsSpan(n, 2048).ToArray();
                            if (missing.TryGetValue(lba, out var old) && !old.AsSpan().SequenceEqual(dataPart)) throw new InvalidDataException("Conflicting logged metadata geometry");
                            missing.TryAdd(lba, dataPart);
                        }
                    }
                }
                if (!plans.Any(p => p.Missing.Count == missing.Count && p.Missing.All(pair =>
                    missing.TryGetValue(pair.Key, out var bytes) && bytes.AsSpan().SequenceEqual(pair.Value))))
                    plans.Add(new(missing, witnesses, exactFit));
            }
            catch (Exception e) when (e is InvalidDataException or OverflowException or KeyNotFoundException) { }
        }
        return plans;
    }
}
