using static DumpToolbox.Core.DicJolietNativeNamespace;
using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

public sealed partial class DicJolietPadusOrderingRecoveryService
{
    private static bool SafeComponent(string value) => value.Length is > 0 and <= 255 && value is not ("." or "..") && !value.Any(c => char.IsControl(c) || c is '/' or '\\' or ':');
    private static bool SafeNativeLeaf(string value)
    {
        if (value.Length is < 1 or > 255 || value is "." or ".." || value.Any(c => c > 255 || c < 32 || c == 127 || c is '/' or ':')) return false;
        if (!value.Contains('\\')) return true;
        // A 0x5C trail byte inside a well-formed CP932 character is not a
        // PRIMARY directory edge. Keep native ancestry from the path table.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp932 = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        try
        {
            byte[] bytes = Encoding.Latin1.GetBytes(value); string decoded = cp932.GetString(bytes);
            return SafeComponent(decoded) && cp932.GetBytes(decoded).AsSpan().SequenceEqual(bytes);
        }
        catch (ArgumentException) { return false; }
    }

    private static NativeEvidence? ReadNative(SkeletonInspectionResult inspection, CancellationToken token)
    {
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[]? R(long lba) => Payload(input, inspection.SectorCount, lba, token);
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        bool Logged(long lba, byte[] bytes) => known.TryGetValue(lba, out var k) && bytes.Length <= 2048 &&
            Enumerable.Range(0, bytes.Length).All(p => k.Known[p] && k.Data[p] == bytes[p]);
        byte[]? pvd = null, svd = null; var descriptors = new HashSet<long>(); bool terminated = false;
        for (long lba = 16; lba < Math.Min(80, inspection.SectorCount); lba++)
        {
            var d = R(lba); if (d is null || !d.AsSpan(1, 5).SequenceEqual("CD001"u8) || d[6] != 1) return null;
            descriptors.Add(lba);
            if (d[0] == 1) { if (pvd is not null || !Logged(lba, d)) return null; pvd = d; }
            if (d[0] == 2) { if (svd is not null || !Logged(lba, d) || d[88] != '%' || d[89] != '/' || d[90] is not (64 or 67 or 69)) return null; svd = d; }
            if (d[0] == 255) { terminated = true; break; }
        }
        if (!terminated || pvd is null || svd is null || !Both(pvd, 80) || !Both(svd, 80) || Le(pvd, 80) > inspection.SectorCount || Le(svd, 80) > inspection.SectorCount ||
            new[] { pvd, svd }.Any(d => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(128)) != 2048 || BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(130)) != 2048) ||
            !Both(pvd, 132) || !Both(svd, 132) || !Both(pvd, 158) || !Both(pvd, 166) || !Both(svd, 158) || !Both(svd, 166)) return null;
        var logical = ReadTable(Le(pvd, 140), Le(pvd, 132), R);
        if (logical is null || !logical.AsSpan().SequenceEqual(DicLogImportService.ReadLoggedPrimaryPathTable(inspection, token))) return null;
        var nodes = ParseTable(logical, false, false); if (nodes is null || nodes[0].Extent != Le(pvd, 158)) return null;
        var primary = new HashSet<long>(descriptors); var seenCopies = new HashSet<(uint, bool)>();
        foreach ((int field, bool big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            uint start = big ? BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(field)) : Le(pvd, field); if (start == 0 || !seenCopies.Add((start, big))) continue;
            var bytes = ReadTable(start, Le(pvd, 132), R); var rows = bytes is null ? null : ParseTable(bytes, big, false);
            if (rows is null || !rows.SequenceEqual(nodes)) return null;
            for (long lba = start; lba < start + (bytes!.Length + 2047L) / 2048; lba++)
                if (!primary.Add(lba) || R(lba) is not byte[] page || !Logged(lba, page)) return null;
        }
        var entries = inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 2) == 0).ToArray();
        if (entries.Length is < 2 or > 100000 || entries.Any(e => !e.CanRestore || (e.IsoFileFlags & 0x84) != 0 || e.ContainsMode2Form2 || e.Extents is { Count: > 1 } ||
                e.IsoRecordExtentLba is uint original && original != e.ExtentLba || e.PhysicalSectorCount > 0 && e.PhysicalSectorCount != (e.DataLength + 2047) / 2048 ||
                e.Extents is { Count: 1 } segments && (segments[0].ExtentLba != e.ExtentLba || segments[0].DataLength != e.DataLength)) ||
            entries.Select(e => Normalize(e.IsoOriginalPath ?? e.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length) return null;
        var entryMap = entries.ToDictionary(e => Normalize(e.IsoOriginalPath ?? e.Path), StringComparer.OrdinalIgnoreCase);
        var files = new List<NativeFile>(); var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var mappedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var complete = new List<DirectoryNode>(); var primaryRecords = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal); int budget = 0;
        foreach (var node in nodes)
        {
            var body = ReadDirectory(node.Extent, R, ref budget); var records = body is null ? null : Records(body); if (records is null) return null;
            uint length = Le(records[0], 10); complete.Add(node with { Length = length }); primaryRecords[node.Path] = records;
            var parent = nodes.Single(n => n.Path == node.Parent);
            if (Le(records[1], 2) != parent.Extent || records.Take(2).Any(r => r[25] != 2 || r[26] != 0 || r[27] != 0)) return null;
            for (long lba = node.Extent; lba < node.Extent + body!.Length / 2048; lba++)
                if (!primary.Add(lba) || R(lba) is not byte[] page || !Logged(lba, page)) return null;
            var children = nodes.Where(n => n.Path != "" && n.Parent == node.Path).ToDictionary(n => n.Name, StringComparer.Ordinal);
            foreach (var record in records.Skip(2))
            {
                int id = record[32]; if (record[1] != 0 || record[26] != 0 || record[27] != 0) return null;
                string name = Encoding.Latin1.GetString(record, 33, id); string leaf = System.Text.RegularExpressions.Regex.Replace(name, @";1$", "");
                if (!SafeNativeLeaf(leaf)) return null;
                string path = node.Path == "" ? leaf : node.Path + "/" + leaf;
                if ((record[25] & 2) != 0) { if (!children.Remove(name, out var child) || child.Extent != Le(record, 2)) return null; continue; }
                if (!name.EndsWith(";1", StringComparison.Ordinal) || leaf.Contains(';') || (record[25] & 0x84) != 0 || !observed.Add(path) || !entryMap.TryGetValue(Normalize(path), out var entry) || !mappedEntries.Add(entry.Path) || entry.ExtentLba != Le(record, 2) || entry.DataLength != Le(record, 10) || entry.IsoFileFlags != record[25] || entry.RecordingTime is null) return null;
                DateTimeOffset time;
                try { if ((sbyte)record[24] is < -48 or > 52) return null; time = new(record[18] + 1900, record[19], record[20], record[21], record[22], record[23], TimeSpan.FromMinutes((sbyte)record[24] * 15)); }
                catch (ArgumentException) { return null; }
                if (time.ToUniversalTime() != entry.RecordingTime.Value.ToUniversalTime() || (long)entry.ExtentLba + (entry.DataLength + 2047) / 2048 > inspection.SectorCount) return null;
                files.Add(new(path, entry.ExtentLba, entry.DataLength, time, record, entry));
            }
            if (children.Count != 0) return null;
        }
        if (complete[0].Length != Le(pvd, 166)) return null;
        var completeByPath = complete.ToDictionary(d => d.Path, StringComparer.Ordinal);
        foreach (var directory in complete)
        {
            var records = primaryRecords[directory.Path]; if (Le(records[1], 10) != completeByPath[directory.Parent].Length) return null;
            foreach (var row in records.Skip(2).Where(r => (r[25] & 2) != 0))
            {
                string name = Encoding.ASCII.GetString(row, 33, row[32]); string child = directory.Path == "" ? name : directory.Path + "/" + name;
                if (Le(row, 10) != completeByPath[child].Length) return null;
            }
        }
        long previousEnd = -1;
        foreach (var file in files.Where(f => f.Length > 0).OrderBy(f => f.Extent))
        { if (file.Extent < previousEnd) return null; previousEnd = file.Extent + (file.Length + 2047) / 2048; }
        if (files.Count != entries.Length || files.Any(f => primary.Any(l => l >= f.Extent && l < f.Extent + (f.Length + 2047) / 2048))) return null;
        if (UnsupportedRawRecipes(inspection).Any(l => primary.Contains(l) || files.Any(f => f.Length > 0 && l >= f.Extent && l < f.Extent + (f.Length + 2047) / 2048))) return null;
        return new(pvd, svd, complete, files, primaryRecords, primary, descriptors, known);
    }
}
