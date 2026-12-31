using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicPhysicalDirectoryIdentityTests
{
    [Theory]
    [InlineData(1, "valid")][InlineData(2, "valid")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "parent")][InlineData(2, "self")]
    [InlineData(1, "endian")][InlineData(2, "logical-conflict")]
    public async Task DuplicateShortAliasesUseUniqueCapturedPhysicalOwners(int mode, string fault)
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var p = DicJolietPrimaryExtentTests.Pages(false, false);
            // Two different primary directories intentionally have the same short alias.
            foreach (int lba in new[] { 20, 22, 28 })
                for (int at = 0; at <= 2040; at++)
                    if (p[lba].AsSpan(at, 8).SequenceEqual("WHITE_02"u8)) p[lba][at + 7] = (byte)'1';
            int row = 0; var visible = new List<int>();
            while (p[28][row] != 0) { visible.Add(row); row += p[28][row]; }
            p[28][visible[2] + 20] = 3; p[28][visible[3] + 20] = 4;
            p[28][visible[2] + 25] = 3;
            foreach (int lba in new[] { 31, 33 })
            {
                int self = p[lba][0], parent = p[lba][self];
                p[lba][20] = (byte)(lba == 31 ? 5 : 6);
                p[lba][self + 20] = (byte)(lba == 31 ? 7 : 8);
                p[lba][25] = (byte)(lba == 31 ? 3 : 2);
                p[lba][self + 25] = (byte)(lba == 31 ? 2 : 3);
                if (lba == 33) p[lba][self + parent + 33] = (byte)'B';
            }
            if (fault == "shared")
            {
                int at = p[33][0]; at += p[33][at];
                Both(p[33].AsSpan(at + 2), 50); Both(p[33].AsSpan(at + 10), 4); p[33][at + 33] = (byte)'A';
            }
            if (fault == "parent") Both(p[33].AsSpan(p[33][0] + 2), 80);
            if (fault == "self") Both(p[33].AsSpan(2), 80);
            if (fault == "endian") p[33][9] ^= 1;
            string image = Path.Combine(dir, "input.bin"), sources = Path.Combine(dir, "files"), log = Path.Combine(dir, "disc_volDesc.txt"), main = Path.Combine(dir, "disc_mainInfo.txt");
            File.WriteAllBytes(image, DicJolietPrimaryExtentTests.Raw(p, mode));
            var dump = new StringBuilder();
            foreach (int lba in new[] { 16, 17, 20, 22, 28, 31, 33 }) DicJolietPrimaryExtentTests.Dump(dump, lba, p[lba]);
            File.WriteAllText(main, dump.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 96\nPath Table Size: 42\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n");
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (int n in new[] { 0, 1 })
            {
                string leaf = n == 0 ? "A" : "B", sourceDir = n == 0 ? "white_maroon" : "white_black";
                if (fault == "logical-conflict") sourceDir = "white_maroon";
                uint extent = n == 0 || fault == "shared" ? 50u : 51u, length = n == 0 || fault == "shared" ? 4u : 5u;
                string file = Path.Combine(sources, sourceDir, leaf + ".bin"); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllBytes(file, new byte[length]);
                string primary = "/WHITE_01/" + (fault == "shared" ? "A" : leaf) + ".BIN";
                var entry = new SkeletonContentEntry(primary + (n == 1 && fault == "shared" ? " @LBA 51" : ""), extent, length, null, null, RequiresSource: true, IsoOriginalPath: primary);
                entries.Add(entry); matches[entry.Path] = new(entry, file, "", false, "Generic hash-trial naming candidate: physical directory fixture", sourceDir + "/" + leaf + ".bin");
            }
            var i = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 96, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            var update = await new DicLogImportService().ApplyMatchedJolietNamesAsync(i, matches, sources, true);
            Assert.True(update.Updated, string.Join(" | ", update.Warnings));
            byte[] bytes = File.ReadAllBytes(image); int user = mode == 1 ? 16 : 24;
            foreach (int lba in new[] { 16, 20, 22, 28, 31, 33 }) Assert.Equal(p[lba], bytes.AsSpan(lba * 2352 + user, 2048).ToArray());
            var children = ReadTable(bytes.AsSpan(24 * 2352 + user, 2048));
            if (fault != "valid") { Assert.Single(children); return; }
            Assert.Equal(2, children.Count);
            var rootPage = bytes.AsSpan(29 * 2352 + user, 2048).ToArray();
            int visibleRow = rootPage[0]; visibleRow += rootPage[visibleRow];
            while (rootPage[visibleRow] != 0)
            {
                string name = Encoding.BigEndianUnicode.GetString(rootPage, visibleRow + 33, rootPage[visibleRow + 32]);
                Assert.Equal(name == "white_maroon" ? 3 : 4, rootPage[visibleRow + 20]);
                Assert.Equal(name == "white_maroon" ? 3 : 2, rootPage[visibleRow + 25]);
                visibleRow += rootPage[visibleRow];
            }
            foreach (var (name, extent) in children)
            {
                bool first = name == "white_maroon";
                var page = bytes.AsSpan(checked((int)extent * 2352 + user), 2048).ToArray();
                Assert.Equal(first ? 5 : 6, page[20]);
                Assert.Equal(first ? 3 : 2, page[25]);
                int parent = page[0]; Assert.Equal(first ? 7 : 8, page[parent + 20]);
                Assert.Equal(first ? 2 : 3, page[parent + 25]);
                int fileRow = parent + page[parent]; Assert.Equal(first ? 50u : 51u, BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(fileRow + 2)));
            }
        }
        finally { Directory.Delete(dir, true); }
    }
    static void Both(Span<byte> b, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(b, value); BinaryPrimitives.WriteUInt32BigEndian(b[4..], value); }
    static Dictionary<string, uint> ReadTable(ReadOnlySpan<byte> page)
    {
        var result = new Dictionary<string, uint>(); int at = 10;
        while (page[at] != 0) { int n = page[at]; result.Add(Encoding.BigEndianUnicode.GetString(page.Slice(at + 8, n)), BinaryPrimitives.ReadUInt32LittleEndian(page.Slice(at + 2))); at += 8 + n + (n & 1); }
        return result;
    }
}
