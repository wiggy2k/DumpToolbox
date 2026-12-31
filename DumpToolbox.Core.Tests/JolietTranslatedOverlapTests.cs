using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class JolietTranslatedOverlapTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task SupplementaryTreeCanPrecedePrimaryWhenEveryRangeIsSafe(int mode, bool occupied)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string image = Path.Combine(root, "native.bin"), main = Path.Combine(root, "disc_mainInfo.txt"), log = Path.Combine(root, "disc_volDesc.txt"), sources = Path.Combine(root, "sources");
            var pages = Enumerable.Range(0, 96).Select(_ => new byte[2048]).ToArray();
            var native = new[] { ("", 30u), ("ONE", 31u), ("TWO", 34u) };
            int table = Table(pages[20], native, false); Table(pages[22], native, true);
            foreach (int lba in new[] { 16, 17 })
            {
                var d = pages[lba]; d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Both(d.AsSpan(80), 96); Both(d.AsSpan(132), (uint)table); d[120] = d[123] = d[124] = d[127] = 1; d[129] = d[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), lba == 16 ? 20u : 36u); BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), lba == 16 ? 22u : 38u);
                "EASY CD CREATOR 5.0 (306)"u8.CopyTo(d.AsSpan(574));
                DicJolietPrimaryExtentTests.Record(d.AsSpan(156), lba == 16 ? 30u : 24u, 2048, true, [0]); if (lba == 17) "%/@"u8.CopyTo(d.AsSpan(88));
            }
            pages[18][0] = 255; "CD001"u8.CopyTo(pages[18].AsSpan(1)); pages[18][6] = 1;
            foreach (var (name, extent) in native)
            {
                int at = DicJolietPrimaryExtentTests.Record(pages[extent], extent, 2048, true, [0]);
                at += DicJolietPrimaryExtentTests.Record(pages[extent].AsSpan(at), 30, 2048, true, [1]);
                if (name.Length == 0) foreach (var child in native.Skip(1)) at += DicJolietPrimaryExtentTests.Record(pages[extent].AsSpan(at), child.Item2, 2048, true, Encoding.ASCII.GetBytes(child.Item1));
                else DicJolietPrimaryExtentTests.Record(pages[extent].AsSpan(at), extent == 31 ? (occupied ? 25u : 50u) : 51u, extent == 31 ? 4u : 5u, false, "A.BIN;1"u8.ToArray());
            }
            File.WriteAllBytes(image, DicJolietPrimaryExtentTests.Raw(pages, mode));
            var dump = new StringBuilder(); foreach (int lba in new[] { 16, 17, 20, 22, 30, 31, 34 }) DicJolietPrimaryExtentTests.Dump(dump, lba, pages[lba]); File.WriteAllText(main, dump.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 96\nPath Table Size: 34\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 30\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var (name, extent) in native) File.AppendAllText(log, $"Length of Directory Identifier: {Math.Max(1,name.Length)}\nLength of Extended Attribute Record: 0\nPosition of Extent: {extent}\nNumber of Upper Directory: 1\nDirectory Identifier: {(name.Length == 0 ? "\0" : name)}\n\n");
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var f in new[] { ("ONE", "One", occupied ? 25u : 50u, 4), ("TWO", "Two", 51u, 5) })
            {
                string file = Path.Combine(sources, f.Item2, "A.bin"); Directory.CreateDirectory(Path.GetDirectoryName(file)!); byte[] bytes = new byte[f.Item4]; File.WriteAllBytes(file, bytes);
                var entry = new SkeletonContentEntry("/" + f.Item1 + "/A.BIN", f.Item3, f.Item4, Convert.ToHexString(SHA1.HashData(bytes)), null, RequiresSource: true, RecordingTime: new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: "/" + f.Item1 + "/A.BIN");
                entries.Add(entry); matches[entry.Path] = new(entry, file, "", false, "Joliet collision alias -> DIC primary ISO9660 record + exact unique size", f.Item2 + "/A.bin");
            }
            var inspection = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 96, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(inspection, matches, sources, false,
                new(JolietRecordOrdering.CaseSensitiveUcs2Identifier, JolietPathTableOrdering.CaseSensitiveUcs2Identifier, true, JolietNameShortening.Preserve, false));
            if (!occupied) Assert.True(preview.Update.Updated, string.Join(" | ", preview.Update.Warnings));
            Assert.Equal(!occupied, preview.Update.Warnings.Any(s => s.Contains("fixed-offset") && s.Contains("-6")));
            Assert.DoesNotContain(preview.Patches, p => p.Offset / 2352 is 30 or 31 or 34 or 50 or 51);
            if (occupied) Assert.DoesNotContain(preview.Patches, p => p.Offset / 2352 == 25);
            else
            {
                int user = mode == 1 ? 16 : 24;
                var body = Assert.Single(preview.Patches, p => p.Offset / 2352 == 36).Replacement;
                Assert.Equal(25u, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(user + 12)));
                Assert.Equal(28u, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(user + 26)));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory][InlineData(1)][InlineData(2)]
    public async Task ATranslatedRootCannotJustifyOverwritingEarlierPrimaryDirectories(int mode)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string image = Path.Combine(root, "native.bin"), main = Path.Combine(root, "disc_mainInfo.txt"), log = Path.Combine(root, "disc_volDesc.txt"), sources = Path.Combine(root, "sources");
            var pages = Enumerable.Range(0, 96).Select(_ => new byte[2048]).ToArray();
            var native = new[] { ("", 28u), ("WHITE_01", 24u), ("WHITE_02", 26u) };
            int table = Table(pages[20], native, false); Table(pages[22], native, true);
            foreach (int lba in new[] { 16, 17 })
            {
                var d = pages[lba]; d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Both(d.AsSpan(80), 96); Both(d.AsSpan(132), (uint)(lba == 16 ? table : 72)); d[120] = d[123] = d[124] = d[127] = 1; d[129] = d[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), lba == 16 ? 20u : 36u); BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), lba == 16 ? 22u : 38u);
                DicJolietPrimaryExtentTests.Record(d.AsSpan(156), lba == 16 ? 28u : 30u, 2048, true, [0]); if (lba == 17) "%/@"u8.CopyTo(d.AsSpan(88));
            }
            pages[18][0] = 255; "CD001"u8.CopyTo(pages[18].AsSpan(1)); pages[18][6] = 1;
            foreach (var (name, extent) in native)
            {
                int at = DicJolietPrimaryExtentTests.Record(pages[extent], extent, 2048, true, [0]);
                at += DicJolietPrimaryExtentTests.Record(pages[extent].AsSpan(at), 28, 2048, true, [1]);
                if (name.Length == 0) foreach (var child in native.Skip(1)) at += DicJolietPrimaryExtentTests.Record(pages[extent].AsSpan(at), child.Item2, 2048, true, Encoding.ASCII.GetBytes(child.Item1));
                else DicJolietPrimaryExtentTests.Record(pages[extent].AsSpan(at), extent == 24 ? 50u : 51u, extent == 24 ? 4u : 5u, false, "A.BIN;1"u8.ToArray());
            }
            File.WriteAllBytes(image, DicJolietPrimaryExtentTests.Raw(pages, mode));
            var dump = new StringBuilder(); foreach (int lba in new[] { 16, 17, 20, 22, 24, 26, 28 }) DicJolietPrimaryExtentTests.Dump(dump, lba, pages[lba]); File.WriteAllText(main, dump.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 96\nPath Table Size: 42\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var (name, extent) in native) File.AppendAllText(log, $"Length of Directory Identifier: {Math.Max(1,name.Length)}\nLength of Extended Attribute Record: 0\nPosition of Extent: {extent}\nNumber of Upper Directory: 1\nDirectory Identifier: {(name.Length == 0 ? "\0" : name)}\n\n");
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var f in new[] { ("WHITE_01", "white_maroon", 50u, 4), ("WHITE_02", "white_black", 51u, 5) })
            {
                string file = Path.Combine(sources, f.Item2, "A.bin"); Directory.CreateDirectory(Path.GetDirectoryName(file)!); byte[] bytes = new byte[f.Item4]; File.WriteAllBytes(file, bytes);
                var entry = new SkeletonContentEntry("/" + f.Item1 + "/A.BIN", f.Item3, f.Item4, Convert.ToHexString(SHA1.HashData(bytes)), null, RequiresSource: true, RecordingTime: new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: "/" + f.Item1 + "/A.BIN");
                entries.Add(entry); matches[entry.Path] = new(entry, file, "", false, "Joliet collision alias -> DIC primary ISO9660 record + exact unique size", f.Item2 + "/A.bin");
            }
            var inspection = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 96, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(inspection, matches, sources, false,
                new(JolietRecordOrdering.CaseSensitiveUcs2Identifier, JolietPathTableOrdering.CaseSensitiveUcs2Identifier, true, JolietNameShortening.Preserve, false));
            Assert.True(preview.Update.Updated, string.Join(" | ", preview.Update.Warnings));
            Assert.DoesNotContain(preview.Update.Warnings, s => s.Contains("fixed-offset"));
            Assert.DoesNotContain(preview.Patches, p => p.Offset / 2352 is 24 or 26 or 28);
            var pathTable = Assert.Single(preview.Patches, p => p.Offset / 2352 == 36).Replacement; int user = mode == 1 ? 16 : 24;
            Assert.Equal(30u, BinaryPrimitives.ReadUInt32LittleEndian(pathTable.AsSpan(user + 2)));
            Assert.Equal(31u, BinaryPrimitives.ReadUInt32LittleEndian(pathTable.AsSpan(user + 12)));
            int third = 10 + 8 + Encoding.BigEndianUnicode.GetByteCount("white_black");
            Assert.Equal(32u, BinaryPrimitives.ReadUInt32LittleEndian(pathTable.AsSpan(user + third + 2)));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> b, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
    private static int Table(byte[] body, (string, uint)[] nodes, bool big)
    {
        int at = 0; foreach (var (name, extent) in nodes) { byte[] id = name.Length == 0 ? [0] : Encoding.ASCII.GetBytes(name); body[at] = (byte)id.Length;
            if (big) { BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(at + 2), extent); BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(at + 6), 1); }
            else { BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(at + 2), extent); BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(at + 6), 1); }
            id.CopyTo(body, at + 8); at += 8 + id.Length + (id.Length & 1); } return at;
    }
}
