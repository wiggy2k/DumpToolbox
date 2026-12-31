using System.Buffers.Binary;

namespace DumpToolbox.Core;
internal sealed class DicSourceCandidateProtection
{
    readonly SkeletonInspectionResult inspection; readonly HashSet<long> primary = []; readonly List<(uint Extent, long Length)> live = [];
    readonly IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known;

    DicSourceCandidateProtection(SkeletonInspectionResult i, CancellationToken token) { inspection = i; known = DicLogImportService.ReadFillEvidence(i, token); }
    DicSourceCandidateProtection(SkeletonInspectionResult i, IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> k) { inspection = i; known = k; }
    internal static DicSourceCandidateProtection TestGuard(SkeletonInspectionResult i, IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known, IEnumerable<long> protectedCells) { var g = new DicSourceCandidateProtection(i, known); g.primary.UnionWith(protectedCells); return g; }
    static void Need(bool x, string s) { if (!x) throw new InvalidDataException("Native protection: " + s); }
    static uint Both(byte[] b, int at) { uint x = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at)); Need(x == BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at + 4)), "both-endian field"); return x; }
    internal static DicSourceCandidateProtection Create(SkeletonInspectionResult inspection, string baseline, CancellationToken ct)
    {
        var guard = new DicSourceCandidateProtection(inspection, ct); using var input = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[] Payload(long lba) { ct.ThrowIfCancellationRequested(); Need(lba >= 0 && lba < inspection.SectorCount, "metadata bounds"); byte[] f = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(f); int u = f[15] == 1 ? 16 : f[15] == 2 && (f[18] & 32) == 0 ? 24 : -1; Need(u > 0, "metadata frame mode"); return f.AsSpan(u, 2048).ToArray(); }
        void Protect(long lba, long cells) { Need(lba >= 0 && cells > 0 && lba + cells <= inspection.SectorCount, "allocation bound"); for (long n = 0; n < cells; n++) guard.primary.Add(lba + n); }
        bool end = false; int pvds = 0; for (long lba = 16; lba < 80 && lba < inspection.SectorCount; lba++)
        {
            byte[] d = Payload(lba); Need(d.AsSpan(1, 5).SequenceEqual("CD001"u8) && d[6] == 1, "descriptor"); Protect(lba, 1); if (d[0] == 255) { end = true; break; }
            Need(d[0] is 1 or 2, "unsupported boot/partition descriptor"); if (d[0] != 1) continue; pvds++;
            long volume = Both(d, 80); Need(volume <= inspection.SectorCount && BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(128)) == 2048 && BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(130)) == 2048, "volume"); uint length = Both(d, 132); Need(length is > 0 and <= 1048576, "PT bound"); List<(uint Extent, ushort Parent, string Name)>? table = null;
            for (int copy = 0; copy < 4; copy++) { bool big = copy >= 2; uint location = big ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(148 + (copy - 2) * 4)) : BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(140 + copy * 4)); if (location == 0) { Need(copy is 1 or 3, "mandatory PT"); continue; } int count = (int)((length + 2047) / 2048); Protect(location, count); byte[] bytes = new byte[count * 2048]; for (int n = 0; n < count; n++) Payload(location + n).CopyTo(bytes, n * 2048); var rows = new List<(uint, ushort, string)>(); for (int p = 0; p < length;) { int n = bytes[p]; Need(n > 0 && p + 8 + n + (n & 1) <= length && rows.Count < 4096 && bytes[p + 1] == 0, "PT row"); uint extent = big ? BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(p + 2)) : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 2)); ushort parent = big ? BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(p + 6)) : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(p + 6)); Need(parent >= 1 && parent <= Math.Max(1, rows.Count), "PT ancestry"); rows.Add((extent, parent, Convert.ToHexString(bytes.AsSpan(p + 8, n)))); p += 8 + n + (n & 1); } if (table == null) table = rows; else Need(table.SequenceEqual(rows), "PT copies disagree"); }
            Need(table is { Count: > 0 } && table[0].Extent == Both(d, 158), "root/PT"); var sizes = new Dictionary<uint, uint> { { Both(d, 158), Both(d, 166) } }; var visited = new HashSet<uint>();
            for (int index = 0; index < table!.Count; index++)
            {
                var node = table[index]; Need(visited.Add(node.Extent) && sizes.TryGetValue(node.Extent, out uint bytes) && bytes is > 0 and <= 8388608 && bytes % 2048 == 0, "complete directory/PT closure"); uint dirSize = sizes[node.Extent]; Protect(node.Extent, dirSize / 2048); var children = new HashSet<uint>(); int ordinal = 0;
                for (int n = 0; n < dirSize / 2048; n++) { byte[] body = Payload(node.Extent + n); for (int p = 0; p < 2048;) { int len = body[p]; if (len == 0) break; Need(len >= 34 && p + len <= 2048 && body[p + 32] + 33 <= len && body[p + 1] == 0 && body[p + 26] == 0 && body[p + 27] == 0, "primary record"); uint extent = Both(body, p + 2), size = Both(body, p + 10); byte flags = body[p + 25]; byte[] name = body.AsSpan(p + 33, body[p + 32]).ToArray(); if (ordinal < 2) { Need((flags & 2) != 0 && name.SequenceEqual(new[] { (byte)ordinal }) && extent == (ordinal == 0 ? node.Extent : table[node.Parent - 1].Extent), "dot ancestry"); ordinal++; } else if ((flags & 2) != 0) { var hits = table.Select((v, i) => (v, i)).Where(x => x.i != index && x.v.Parent == index + 1 && x.v.Name == Convert.ToHexString(name) && x.v.Extent == extent).ToArray(); Need(hits.Length == 1 && children.Add(extent) && sizes.TryAdd(extent, size), "child reciprocal closure"); } else { Need((flags & 0x84) == 0 && (long)extent + (size + 2047L) / 2048 <= inspection.SectorCount, "live extent"); if (size > 0) guard.live.Add((extent, size)); else if (extent < volume) Protect(extent, 1); } p += len; } }
                Need(ordinal == 2 && children.Count == table.Select((v, i) => (v, i)).Count(x => x.i != index && x.v.Parent == index + 1), "all primary children");
            }
        }
        Need(end && pvds > 0, "complete descriptors"); using var data = File.OpenRead(baseline); foreach (var k in guard.known) { ct.ThrowIfCancellationRequested(); Need(k.Key >= 0 && k.Key < inspection.SectorCount, "capture bounds"); byte[] frame = new byte[2352]; data.Position = k.Key * 2352; data.ReadExactly(frame); int u = frame[15] == 1 ? 16 : 24; for (int n = 0; n < 2048; n++) Need(!k.Value.Known[n] || frame[u + n] == k.Value.Data[n], "baseline known byte"); }
        foreach (var raw in inspection.DicExactRawSectorOverrides ?? new Dictionary<long, byte[]>()) { byte[] frame = new byte[2352]; data.Position = raw.Key * 2352; data.ReadExactly(frame); Need(frame.AsSpan().SequenceEqual(raw.Value), "baseline exact raw capture"); }
        foreach (var header in inspection.DicRawHeaderOverrides ?? new Dictionary<long, byte[]>()) { Need(header.Value.Length is 3 or 4, "header capture length"); byte[] frame = new byte[2352]; data.Position = header.Key * 2352; data.ReadExactly(frame); Need(frame.AsSpan(12, header.Value.Length).SequenceEqual(header.Value), "baseline header capture"); }
        foreach (var xa in inspection.DicXaSubheaderOverrides ?? new Dictionary<long, byte[]>()) { Need(xa.Value.Length == 8, "XA capture length"); byte[] frame = new byte[2352]; data.Position = xa.Key * 2352; data.ReadExactly(frame); Need(frame.AsSpan(16, 8).SequenceEqual(xa.Value), "baseline XA capture"); }
        return guard;
    }
    internal bool Allows(IReadOnlyList<ImageBytePatch> patches)
    {
        var recipes = (inspection.DicExactZeroSectorLbas ?? new HashSet<long>()).Concat(inspection.DicFill55ExceptHeaderLbas ?? new HashSet<long>()).Concat(inspection.DicLoggedFill55ExceptHeaderLbas ?? new HashSet<long>()).Concat(inspection.DicUnresolvedEccEdcMismatchLbas ?? new HashSet<long>()).Concat(inspection.DicMode2Form1QFaultLbas ?? new HashSet<long>()).Concat(inspection.NoEdcLbas ?? new HashSet<long>()).Concat(inspection.DicBlockIndicatorLbas).Concat(inspection.DicMode1ReservedOverrides.Keys).ToHashSet();
        if (patches.Any(p => p.Offset < 0 || p.Offset % 2352 != 0 || p.Original.Length != 2352 || p.Replacement.Length != 2352 || primary.Contains(p.Offset / 2352) || recipes.Contains(p.Offset / 2352) || inspection.DicExactMainInfoLbas?.Contains(p.Offset / 2352) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(p.Offset / 2352) == true)) return false;
        return TestContext(patches, known, live);
    }
    internal static bool TestContext(IReadOnlyList<ImageBytePatch> patches, IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known, IReadOnlyList<(uint Extent, long Length)> live)
     => DicForwardIsoAliasRecoveryService.PreservesContextBytes(patches, known, live);
}


