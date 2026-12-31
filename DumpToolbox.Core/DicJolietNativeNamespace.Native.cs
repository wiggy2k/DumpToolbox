using System.Buffers.Binary;
using System.Text;

using DumpToolbox.Core;
namespace DumpToolbox.Core;

internal sealed partial class DicJolietNativeNamespace
{
    internal sealed record DirectoryNode(string Path, string Parent, string Name, uint Extent, uint Length = 0);
    internal sealed record NativeFile(string Path, uint Extent, long Length, DateTimeOffset Time, byte[] Record, SkeletonContentEntry Entry);
    internal sealed record NativeEvidence(byte[] Pvd, byte[] Svd, IReadOnlyList<DirectoryNode> Directories,
        IReadOnlyList<NativeFile> Files, IReadOnlyDictionary<string, List<byte[]>> PrimaryRecords, HashSet<long> Primary, HashSet<long> Descriptors,
        IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> Known);

    internal static uint Le(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    internal static bool Both(byte[] bytes, int offset) => Le(bytes, offset) == BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 4));
    internal static string Parent(string path) { int slash = path.LastIndexOf('/'); return slash < 0 ? "" : path[..slash]; }
    internal static string Leaf(string path) { int slash = path.LastIndexOf('/'); return slash < 0 ? path : path[(slash + 1)..]; }
    internal static string Normalize(string path) => System.Text.RegularExpressions.Regex.Replace(path.Replace('\\', '/').Trim('/'), @";\d+(?=/|$)", "");
    private static bool SafeComponent(string value, bool extended = false) => value.Length is > 0 and <= 255 && value is not ("." or "..") && !value.Any(c => !extended && c > 127 || char.IsControl(c) || c is '/' or '\\' or ':');
    private static bool SafePrimaryBytes(string value) => value.Length is > 0 and <= 255 && value is not ("." or "..") && !value.Any(c => c < 32 || c > 255 || c == 127 || c is '/' or '\\' or ':');

    internal static byte[]? Payload(FileStream input, long count, long lba, CancellationToken token,
        IReadOnlyDictionary<long, ImageBytePatch>? overlay = null)
    {
        token.ThrowIfCancellationRequested(); if (lba < 0 || lba >= count) return null;
        var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
        // Validate the original too: a metadata preview is not authority to
        // repair an unlogged framing/protection fault in its writable cells.
        if (!CanonicalFrame(frame, lba)) return null;
        if (overlay?.TryGetValue(lba * 2352, out var patch) == true)
        { if (!frame.AsSpan().SequenceEqual(patch.Original) || !CanonicalFrame(patch.Replacement, lba)) return null; frame = patch.Replacement; }
        int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
        return frame.AsSpan(user, 2048).ToArray();
    }

    internal static bool CanonicalFrame(byte[] frame, long lba)
    {
        if (DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame) < 0 || frame[0] != 0 || frame[11] != 0 || frame.AsSpan(1, 10).ContainsAnyExcept((byte)255)) return false;
        long address = lba + 150; byte Bcd(long n) => (byte)((n / 10 << 4) | n % 10);
        if (frame[12] != Bcd(address / 4500) || frame[13] != Bcd(address / 75 % 60) || frame[14] != Bcd(address % 75)) return false;
        var copy = (byte[])frame.Clone(); SkeletonResurrectionService.RebuildForm1ProtectionFields(copy); return copy.AsSpan().SequenceEqual(frame);
    }

    internal static byte[]? ReadTable(uint lba, uint length, Func<long, byte[]?> read)
    {
        if (lba == 0 || length is < 10 or > 1048576) return null;
        var bytes = new byte[length];
        for (int p = 0; p < bytes.Length; p += 2048)
        { var sector = read(lba + p / 2048); if (sector is null) return null; sector.AsSpan(0, Math.Min(2048, bytes.Length - p)).CopyTo(bytes.AsSpan(p)); }
        return bytes;
    }

    internal static List<DirectoryNode>? ParseTable(byte[] bytes, bool big, bool unicode, bool allowRootPadding = false, bool extended = false)
    {
        var nodes = new List<DirectoryNode>(); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int p = 0; p < bytes.Length;)
        {
            if (p + 8 > bytes.Length) return null;
            int n = bytes[p], length = 8 + n + (n & 1); if (n == 0 || p + length > bytes.Length || bytes[p + 1] != 0 ||
                (n & 1) != 0 && bytes[p + 8 + n] != 0 && !(allowRootPadding && big && p == 0 && n == 1)) return null;
            ushort parent = big ? BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(p + 6)) : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(p + 6));
            uint extent = big ? BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(p + 2)) : Le(bytes, p + 2);
            string name, path, parentPath;
            if (nodes.Count == 0) { if (n != 1 || bytes[p + 8] != 0 || parent != 1) return null; name = path = parentPath = ""; }
            else
            {
                if (parent == 0 || parent > nodes.Count || unicode && (n & 1) != 0 || !unicode && !extended && bytes.AsSpan(p + 8, n).ContainsAnyInRange((byte)128, (byte)255)) return null;
                name = (unicode ? Encoding.BigEndianUnicode : extended ? Encoding.Latin1 : Encoding.ASCII).GetString(bytes, p + 8, n);
                if (!(extended && !unicode ? SafePrimaryBytes(name) : SafeComponent(name, extended))) return null;
                parentPath = nodes[parent - 1].Path; path = parentPath.Length == 0 ? name : parentPath + "/" + name;
            }
            if (!paths.Add(path)) return null;
            nodes.Add(new(path, parentPath, name, extent)); if (nodes.Count > 4096) return null; p += length;
        }
        return nodes.Count > 0 && nodes.Select(n => n.Extent).Distinct().Count() == nodes.Count ? nodes : null;
    }

    internal static byte[]? ReadDirectory(uint extent, Func<long, byte[]?> read, ref int sectorBudget)
    {
        var first = read(extent);
        if (first is null || first[0] < 34 || first[1] != 0 || first[25] != 2 || first[26] != 0 || first[27] != 0 || first[32] != 1 || first[33] != 0 || !Both(first, 2) || Le(first, 2) != extent || !Both(first, 10)) return null;
        uint length = Le(first, 10); int sectors = checked((int)((length + 2047L) / 2048));
        if (length < 68 || sectors > 4096 || (sectorBudget += sectors) > 16384) return null;
        var body = new byte[sectors * 2048]; first.CopyTo(body, 0);
        for (int n = 1; n < sectors; n++) { var sector = read(extent + n); if (sector is null) return null; sector.CopyTo(body, n * 2048); }
        return body;
    }

    internal static List<byte[]>? Records(byte[] body)
    {
        var rows = new List<byte[]>();
        for (int sector = 0; sector < body.Length; sector += 2048)
            for (int p = sector; p < sector + 2048;)
            {
                int n = body[p]; if (n == 0) { if (body.AsSpan(p, sector + 2048 - p).ContainsAnyExcept((byte)0)) return null; break; }
                if (n < 34 || p + n > sector + 2048 || body[p + 32] == 0 || body[p + 32] + 33 > n || !Both(body, p + 2) || !Both(body, p + 10) ||
                    BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(p + 28)) != BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(p + 30))) return null;
                rows.Add(body.AsSpan(p, n).ToArray()); p += n;
            }
        return rows.Count >= 2 && rows[0][32] == 1 && rows[0][33] == 0 && rows[1][32] == 1 && rows[1][33] == 1 ? rows : null;
    }

    private static NativeEvidence? ReadNative(SkeletonInspectionResult inspection, CancellationToken token, Action<string>? declined = null, bool extended = false,
        bool allowReservedPrimaryCopies = false)
    {
        NativeEvidence? Reject([System.Runtime.CompilerServices.CallerLineNumber] int check = 0)
        { declined?.Invoke($"Native namespace evidence check {check} declined; captured directories, geometry, names, timestamps and framing must all be consistent."); return null; }
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[]? R(long lba) => Payload(input, inspection.SectorCount, lba, token);
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        bool Logged(long lba, byte[] bytes) => known.TryGetValue(lba, out var k) && bytes.Length <= 2048 &&
            Enumerable.Range(0, bytes.Length).All(p => k.Known[p] && k.Data[p] == bytes[p]);
        byte[]? pvd = null, svd = null; var descriptors = new HashSet<long>(); bool terminated = false;
        for (long lba = 16; lba < Math.Min(80, inspection.SectorCount); lba++)
        {
            var d = R(lba); if (d is null || !d.AsSpan(1, 5).SequenceEqual("CD001"u8) || d[6] != 1) return Reject();
            descriptors.Add(lba);
            // Every PRIMARY copy must be independently fully captured. A record-only
            // candidate can preserve differing reserved trailers, provided every
            // defined field (including application use) is identical. Other
            // recovery families retain their stricter byte-identical requirement.
            if (d[0] == 1) { if (!Logged(lba, d) || pvd is not null &&
                !pvd.AsSpan(0, allowReservedPrimaryCopies ? 1395 : 2048).SequenceEqual(d.AsSpan(0, allowReservedPrimaryCopies ? 1395 : 2048))) return Reject(); pvd ??= d; }
            if (d[0] == 2) { if (svd is not null || !Logged(lba, d) || d[88] != '%' || d[89] != '/' || d[90] is not (64 or 67 or 69)) return Reject(); svd = d; }
            if (d[0] == 255) { terminated = true; break; }
        }
        if (!terminated || pvd is null || svd is null || !Both(pvd, 80) || !Both(svd, 80) || Le(pvd, 80) > inspection.SectorCount || Le(svd, 80) > inspection.SectorCount ||
            new[] { pvd, svd }.Any(d => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(128)) != 2048 || BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(130)) != 2048) ||
            !Both(pvd, 132) || !Both(svd, 132) || !Both(pvd, 158) || !Both(pvd, 166) || !Both(svd, 158) || !Both(svd, 166)) return Reject();
        var logical = ReadTable(Le(pvd, 140), Le(pvd, 132), R);
        if (logical is null || !logical.AsSpan().SequenceEqual(DicLogImportService.ReadLoggedPrimaryPathTable(inspection, token))) return Reject();
        var nodes = ParseTable(logical, false, false, extended: extended); if (nodes is null || nodes[0].Extent != Le(pvd, 158)) return Reject();
        var primary = new HashSet<long>(descriptors); var seenCopies = new HashSet<(uint, bool)>();
        foreach ((int field, bool big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            uint start = big ? BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(field)) : Le(pvd, field); if (start == 0 || !seenCopies.Add((start, big))) continue;
            var bytes = ReadTable(start, Le(pvd, 132), R); var rows = bytes is null ? null : ParseTable(bytes, big, false, allowRootPadding: true, extended: extended);
            if (rows is null || !rows.SequenceEqual(nodes)) return Reject();
            for (long lba = start; lba < start + (bytes!.Length + 2047L) / 2048; lba++)
                if (!primary.Add(lba) || R(lba) is not byte[] page || !Logged(lba, page)) return Reject();
        }
        var entries = inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 2) == 0).ToArray();
        if (entries.Length is < 2 or > 100000 || entries.Any(e => !e.CanRestore || (e.IsoFileFlags & 0x84) != 0 || e.ContainsMode2Form2 || e.Extents is { Count: > 1 } ||
                e.IsoRecordExtentLba is uint original && original != e.ExtentLba || e.PhysicalSectorCount > 0 && e.PhysicalSectorCount != (e.DataLength + 2047) / 2048 ||
                e.Extents is { Count: 1 } segments && (segments[0].ExtentLba != e.ExtentLba || segments[0].DataLength != e.DataLength)) ||
            entries.Select(e => Normalize(e.IsoOriginalPath ?? e.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length) return Reject();
        var entryMap = entries.ToDictionary(e => Normalize(e.IsoOriginalPath ?? e.Path), StringComparer.OrdinalIgnoreCase);
        var versions = new HashSet<bool>(); var files = new List<NativeFile>(); var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var complete = new List<DirectoryNode>(); var primaryRecords = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal); int budget = 0;
        foreach (var node in nodes)
        {
            var body = ReadDirectory(node.Extent, R, ref budget); var records = body is null ? null : Records(body); if (records is null) return Reject();
            uint length = Le(records[0], 10); complete.Add(node with { Length = length }); primaryRecords[node.Path] = records;
            var parent = nodes.Single(n => n.Path == node.Parent);
            if (Le(records[1], 2) != parent.Extent || records.Take(2).Any(r => r[25] != 2 || r[26] != 0 || r[27] != 0)) return Reject();
            for (long lba = node.Extent; lba < node.Extent + body!.Length / 2048; lba++)
                if (!primary.Add(lba) || R(lba) is not byte[] page || !Logged(lba, page)) return Reject();
            var children = nodes.Where(n => n.Path != "" && n.Parent == node.Path).ToDictionary(n => n.Name, StringComparer.Ordinal);
            foreach (var record in records.Skip(2))
            {
                int id = record[32]; if (record[1] != 0 || record[26] != 0 || record[27] != 0 || !extended && record.AsSpan(33, id).ContainsAnyInRange((byte)128, (byte)255)) return Reject();
                string name = (extended ? Encoding.Latin1 : Encoding.ASCII).GetString(record, 33, id); string leaf = System.Text.RegularExpressions.Regex.Replace(name, @";1$", "");
                if (!(extended ? SafePrimaryBytes(leaf) : SafeComponent(leaf))) return Reject();
                string path = node.Path == "" ? leaf : node.Path + "/" + leaf;
                if ((record[25] & 2) != 0) { if (!children.Remove(name, out var child) || child.Extent != Le(record, 2)) return Reject(); continue; }
                bool version = name.EndsWith(";1", StringComparison.Ordinal); versions.Add(version);
                if (leaf.Contains(';') || versions.Count != 1 || (record[25] & 0x84) != 0 || !observed.Add(path) || !entryMap.TryGetValue(path, out var entry) || entry.ExtentLba != Le(record, 2) || entry.DataLength != Le(record, 10) || entry.IsoFileFlags != record[25] || entry.RecordingTime is null) return Reject();
                DateTimeOffset time;
                try { if ((sbyte)record[24] is < -48 or > 52) return Reject(); time = new(record[18] + 1900, record[19], record[20], record[21], record[22], record[23], TimeSpan.FromMinutes((sbyte)record[24] * 15)); }
                catch (ArgumentException) { return Reject(); }
                if (time.ToUniversalTime() != entry.RecordingTime.Value.ToUniversalTime() || (long)entry.ExtentLba + (entry.DataLength + 2047) / 2048 > inspection.SectorCount) return Reject();
                files.Add(new(path, entry.ExtentLba, entry.DataLength, time, record, entry));
            }
            if (children.Count != 0) return Reject();
        }
        if (complete[0].Length != Le(pvd, 166)) return Reject();
        var completeByPath = complete.ToDictionary(d => d.Path, StringComparer.Ordinal);
        foreach (var directory in complete)
        {
            var records = primaryRecords[directory.Path]; if (Le(records[1], 10) != completeByPath[directory.Parent].Length) return Reject();
            foreach (var row in records.Skip(2).Where(r => (r[25] & 2) != 0))
            {
                string name = (extended ? Encoding.Latin1 : Encoding.ASCII).GetString(row, 33, row[32]); string child = directory.Path == "" ? name : directory.Path + "/" + name;
                if (Le(row, 10) != completeByPath[child].Length) return Reject();
            }
        }
        long previousEnd = -1;
        foreach (var file in files.Where(f => f.Length > 0).OrderBy(f => f.Extent))
        { if (file.Extent < previousEnd) return Reject(); previousEnd = file.Extent + (file.Length + 2047) / 2048; }
        if (files.Count != entries.Length || files.Any(f => primary.Any(l => l >= f.Extent && l < f.Extent + (f.Length + 2047) / 2048))) return Reject();
        if (UnsupportedRawRecipes(inspection).Any(l => primary.Contains(l) || files.Any(f => f.Length > 0 && l >= f.Extent && l < f.Extent + (f.Length + 2047) / 2048))) return Reject();
        return new(pvd, svd, complete, files, primaryRecords, primary, descriptors, known);
    }
}


