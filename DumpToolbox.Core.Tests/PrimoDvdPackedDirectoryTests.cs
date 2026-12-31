using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class PrimoDvdPackedDirectoryTests
{
    [Theory]
    [InlineData(1, "2.0.837", 35, true)]
    [InlineData(2, "2.0.837", 35, true)]
    [InlineData(1, "2.0.930", 35, false)]
    [InlineData(1, "2.0.753", 35, false)]
    [InlineData(2, "2.0.837", 36, false)]
    [InlineData(1, "2.0.837", 34, false)]
    public async Task ExactNativeWindowRetainsVersionsAndOwnParentTimes(int mode, string build, int firstFile, bool packed)
    {
        string root = Path.Combine(Path.GetTempPath(), "primo-packed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string sources = Path.Combine(root, "files"), path = Path.Combine(root, "metadata.bin"),
                log = Path.Combine(root, "disc_volDesc.txt"), main = Path.Combine(root, "disc_mainInfo.txt");
            var pages = Enumerable.Range(0, 96).Select(_ => new byte[2048]).ToArray();
            var nodes = new[] { (Name: "", Lba: 28u), (Name: "A", Lba: 29u), (Name: "B", Lba: 30u) };
            foreach (var (lba, big, supplementary) in new[] { (20, false, false), (22, true, false), (24, false, true), (26, true, true) })
            {
                int at = 0;
                foreach (var node in nodes)
                {
                    byte[] name = node.Name == "" ? [0] : (supplementary ? Encoding.BigEndianUnicode : Encoding.ASCII).GetBytes(node.Name);
                    var p = pages[lba]; p[at] = (byte)name.Length; uint extent = node.Lba + (supplementary ? 3u : 0);
                    if (big) { BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(at + 2), extent); BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(at + 6), 1); }
                    else { BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(at + 2), extent); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(at + 6), 1); }
                    name.CopyTo(p, at + 8); at += 8 + name.Length + (name.Length & 1);
                }
            }
            foreach (int lba in new[] { 16, 17 })
            {
                var p = pages[lba]; p[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1;
                Both(p.AsSpan(80), 96); Both(p.AsSpan(132), 30); p[129] = p[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(140), lba == 16 ? 20u : 24u);
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(148), lba == 16 ? 22u : 26u);
                DicJolietPrimaryExtentTests.Record(p.AsSpan(156), lba == 16 ? 28u : 31u, 2048, true, [0]);
                if (lba == 17) "%/E"u8.CopyTo(p.AsSpan(88));
                Encoding.ASCII.GetBytes("PRASSI PRIMODVD 2.0 - BUILD " + build).CopyTo(p, 574);
            }
            pages[18][0] = 255; "CD001"u8.CopyTo(pages[18].AsSpan(1)); pages[18][6] = 1;
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var node in nodes)
            {
                var p = pages[node.Lba]; int at = DicJolietPrimaryExtentTests.Record(p, node.Lba, 2048, true, [0]);
                p[18] = (byte)(98 + node.Lba - 28);
                at += DicJolietPrimaryExtentTests.Record(p.AsSpan(at), 28, 2048, true, [1]);
                if (node.Name == "")
                {
                    foreach (var child in nodes.Skip(1)) { int start = at; at += DicJolietPrimaryExtentTests.Record(p.AsSpan(at), child.Lba, 2048, true, Encoding.ASCII.GetBytes(child.Name)); p[start + 18] = (byte)(98 + child.Lba - 28); }
                    continue;
                }
                int count = node.Name == "A" ? 12 : 1;
                for (int n = 0; n < count; n++)
                {
                    string alias = $"F{n:D7}.DAT", name = new string('x', 56) + $"{n:D4}.dat";
                    uint extent = (uint)(firstFile + (node.Name == "A" ? n : 12));
                    at += DicJolietPrimaryExtentTests.Record(p.AsSpan(at), extent, 1, false, Encoding.ASCII.GetBytes(alias));
                    string file = Path.Combine(sources, node.Name, name); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllBytes(file, [(byte)extent]); pages[extent][0] = (byte)extent;
                    var e = new SkeletonContentEntry("/" + node.Name + "/" + alias, extent, 1, null, null, RequiresSource: true);
                    entries.Add(e); matches[e.Path] = new(e, file, "", false, "Joliet collision alias -> DIC primary ISO9660 record + exact unique size", node.Name + "/" + name);
                }
            }
            var before = DicJolietPrimaryExtentTests.Raw(pages, mode); File.WriteAllBytes(path, before);
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int lba in new[] { 16, 17, 18, 20, 22, 28, 29, 30 }) DicJolietPrimaryExtentTests.Dump(text, lba, pages[lba]);
            File.WriteAllText(main, text.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 96\nPath Table Size: 30\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var node in nodes) File.AppendAllText(log, $"Length of Directory Identifier: {Math.Max(1, node.Name.Length)}\nLength of Extended Attribute Record: 0\nPosition of Extent: {node.Lba}\nNumber of Upper Directory: 1\nDirectory Identifier: {(node.Name == "" ? "\0" : node.Name)}\n\n");
            var i = new SkeletonInspectionResult(path, log, SkeletonImageKind.Raw2352, 2352, 0, 96, entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            var update = await new DicLogImportService().ApplyMatchedJolietNamesAsync(i, matches, sources, false);
            Assert.True(update.Updated, string.Join(" | ", update.Warnings));
            Assert.Equal(packed, update.Warnings.Any(w => w.Contains("logged PrimoDVD build")));
            byte[] result = File.ReadAllBytes(path); int user = mode == 1 ? 16 : 24;
            Assert.True(before.AsSpan(28 * 2352, 3 * 2352).SequenceEqual(result.AsSpan(28 * 2352, 3 * 2352)));
            if (build == "2.0.753")
            {
                int parent = result[32 * 2352 + user];
                Assert.Equal(99, result[32 * 2352 + user + parent + 18]);
            }
            if (packed)
            {
                Assert.Equal(4096u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(32 * 2352 + user + 10)));
                int parent = result[32 * 2352 + user]; Assert.Equal(99, result[32 * 2352 + user + parent + 18]);
                Assert.Equal(34u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(34 * 2352 + user + 2)));
                Assert.True(result.AsSpan(32 * 2352 + user, 2048).IndexOf(Encoding.BigEndianUnicode.GetBytes(";1")) >= 0);
            }
            foreach (var match in matches.Values) Assert.Equal([(byte)match.Entry.ExtentLba], File.ReadAllBytes(match.SourcePath));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> p, uint value)
    { BinaryPrimitives.WriteUInt32LittleEndian(p, value); BinaryPrimitives.WriteUInt32BigEndian(p[4..], value); }
}
