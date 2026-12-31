using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;
using static DumpToolbox.Core.Tests.DicJolietPrimaryExtentTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicPrimaryTableAllocationTests
{
    [Theory]
    [InlineData(1, null)] [InlineData(2, null)]
    [InlineData(1, "file")] [InlineData(2, "file")]
    [InlineData(1, "optional primary table")] [InlineData(2, "optional primary table")]
    public async Task FirstPassUsesAnchoredContiguousSpaceWithoutOverwritingAnyPrimaryTable(int mode, string? conflict)
    {
        string dir = Path.Combine(Path.GetTempPath(), "primary-table-allocation-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var p = Enumerable.Range(0, 96).Select(_ => new byte[2048]).ToArray();
            foreach (int l in new[] { 21, 22 }) Table(p[l], 26, "FOLDER", 23, l == 22, false);
            foreach (int l in new[] { 19, 20 }) Table(p[l], 24, "folder", 25, l == 20, true);
            foreach (int l in new[] { 16, 17 })
            {
                var d = p[l]; d[0] = (byte)(l == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Both(d.AsSpan(80), 96); Both(d.AsSpan(132), (uint)(l == 16 ? 24 : 30)); d[129] = d[130] = 8;
                d[120] = d[123] = d[124] = d[127] = 1;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), (uint)(l == 16 ? 21 : 19));
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), (uint)(l == 16 ? 22 : 20));
                Record(d.AsSpan(156), (uint)(l == 16 ? 26 : 24), (uint)(l == 16 ? 206 : 222), true, [0]);
                "PADUS PFC Version 3.00.05.777"u8.CopyTo(d.AsSpan(574));
            }
            "%/@"u8.CopyTo(p[17].AsSpan(88)); p[18][0] = 255; "CD001"u8.CopyTo(p[18].AsSpan(1)); p[18][6] = 1;
            Record(p[26], 26, 206, true, [0]); Record(p[26].AsSpan(48), 26, 206, true, [1]);
            uint tag = conflict == "file" ? 25u : 50u;
            int at = 96; at += Record(p[26].AsSpan(at), tag, 3, false, "TAG.DAT;1"u8.ToArray()); Record(p[26].AsSpan(at), 23, 150, true, "FOLDER"u8.ToArray());
            Record(p[23], 23, 150, true, [0]); Record(p[23].AsSpan(48), 26, 206, true, [1]); Record(p[23].AsSpan(96), 51, 4, false, "A.BIN;1"u8.ToArray());
            Record(p[24], 24, 222, true, [0]); Record(p[24].AsSpan(48), 24, 222, true, [1]);
            new byte[] { 1, 2, 3 }.CopyTo(p[tag], 0); new byte[] { 4, 5, 6, 7 }.CopyTo(p[51], 0);
            if (conflict == "optional primary table") { BinaryPrimitives.WriteUInt32LittleEndian(p[16].AsSpan(144), 25); p[25] = p[21].ToArray(); }
            string image = Path.Combine(dir, "image.bin"), main = Path.Combine(dir, "disc_mainInfo.txt"), log = Path.Combine(dir, "disc_volDesc.txt"), sources = Path.Combine(dir, "files");
            File.WriteAllBytes(image, Raw(p, mode)); var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int l in new[] { 16, 17, 21, 22, 23, 26 }) Dump(text, l, p[l]); if (conflict == "optional primary table") Dump(text, 25, p[25]); File.WriteAllText(main, text.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 96\nPath Table Size: 24\nLocation of Occurrence of Path Table: 21\nLength of Directory Record: 48\nLocation of Extent: 26\nData Length: 206\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000021, 0x00015]: Path Table Record ==========\n");
            foreach (var n in new[] { ("\0", 26), ("FOLDER", 23) }) File.AppendAllText(log, $"Length of Directory Identifier: {n.Item1.Length}\nLength of Extended Attribute Record: 0\nPosition of Extent: {n.Item2}\nNumber of Upper Directory: 1\nDirectory Identifier: {n.Item1}\n\n");
            Directory.CreateDirectory(Path.Combine(sources, "folder")); File.WriteAllBytes(Path.Combine(sources, "Tag.dat"), [1, 2, 3]); File.WriteAllBytes(Path.Combine(sources, "folder", "A.bin"), [4, 5, 6, 7]);
            var a = new SkeletonContentEntry("/TAG.DAT", tag, 3, null, null, RequiresSource: true, RecordingTime: new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var b = new SkeletonContentEntry("/FOLDER/A.BIN", 51, 4, null, null, RequiresSource: true, RecordingTime: a.RecordingTime);
            var matches = new Dictionary<string, SkeletonSourceMatch> { [a.Path] = new(a, Path.Combine(sources, "Tag.dat"), "", false, "ISO9660 exact relative path+filename+size", "Tag.dat"), [b.Path] = new(b, Path.Combine(sources, "folder", "A.bin"), "", false, "ISO9660 exact relative path+filename+size", "folder/A.bin") };
            var i = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 96, [a, b], "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            byte[] initial = File.ReadAllBytes(image); int user = mode == 1 ? 16 : 24;
            var update = await new DicLogImportService().ApplyMatchedJolietNamesAsync(i, matches, sources, false);
            byte[] result = File.ReadAllBytes(image);
            Assert.Equal(p[22], result.AsSpan(22 * 2352 + user, 2048).ToArray());
            Assert.Equal(p[tag], result.AsSpan((int)tag * 2352 + user, 2048).ToArray());
            if (conflict is not null) { Assert.False(update.Updated); return; }
            Assert.True(update.Updated, string.Join(" | ", update.Warnings));
            Assert.Equal(25u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(19 * 2352 + user + 12)));
            Assert.Equal(25u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(25 * 2352 + user + 2)));
            Assert.Contains(update.Warnings, w => w.Contains("overlapping a declared primary path-table copy"));
            // The independent explicit allocator must produce identical bytes.
            string expected = Path.Combine(dir, "explicit.bin"); File.WriteAllBytes(expected, initial);
            var trial = i with { SkeletonPath = expected }; var varied = await new DicLogImportService().ApplyMatchedJolietNamesAsync(trial, matches, sources, false,
                recordOrderingOverride: update.RecordOrdering, pathTableOrderingOverride: update.PathTableOrdering,
                namingVariation: new(update.RecordOrdering!.Value, update.PathTableOrdering!.Value, true, JolietNameShortening.Preserve, false, DirectoryAllocation: JolietDirectoryAllocation.ContiguousPathTable));
            Assert.True(varied.Updated); Assert.Equal(File.ReadAllBytes(expected), result);
        }
        finally { Directory.Delete(dir, true); }
    }
    static void Both(Span<byte> bytes, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    static int Record(Span<byte> bytes, uint extent, uint count, bool directory, byte[] name)
    { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0) + 14; var r = bytes[..n]; r.Clear(); r[0] = (byte)n; Both(r[2..], extent); Both(r[10..], count); r[18] = 98; r[19] = r[20] = r[28] = r[31] = 1; r[25] = (byte)(directory ? 2 : 0); r[32] = (byte)name.Length; name.CopyTo(r[33..]); int use = n - 14; r[use + 6] = (byte)'X'; r[use + 7] = (byte)'A'; return n; }
    static void Table(byte[] page, uint root, string child, uint childExtent, bool big, bool unicode)
    { int at = 0; foreach (var row in new[] { (Name: "", Extent: root), (Name: child, Extent: childExtent) }) { byte[] n = row.Name.Length == 0 ? [0] : (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetBytes(row.Name); page[at] = (byte)n.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(at + 2), row.Extent); page[at + 7] = 1; } else { BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(at + 2), row.Extent); page[at + 6] = 1; } n.CopyTo(page, at + 8); at += 8 + n.Length + (n.Length & 1); } }
}
