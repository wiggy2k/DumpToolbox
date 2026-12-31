using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicFoldedShiftJisPackedTests
{
    [Theory]
    [InlineData(1, "match", false)]
    [InlineData(2, "match", false)]
    [InlineData(1, "md5", false)]
    [InlineData(2, "sha1", false)]
    [InlineData(1, "capture", false)]
    [InlineData(1, "match", true)]
    [InlineData(2, "match", true)]
    [InlineData(1, "md5", true)]
    [InlineData(2, "sha1", true)]
    [InlineData(1, "capture", true)]
    public async Task RecordsAndPlacementKeepIndependentNativeRecordTableNumbers(int mode, string fault, bool existingLayout)
    {
        string root = Path.Combine(Path.GetTempPath(), "folded-sjis-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); var sjis = Encoding.GetEncoding(932);
            string path = Path.Combine(root, "baseline.bin"), sources = Path.Combine(root, "files"), main = Path.Combine(root, "disc_mainInfo.txt"), log = Path.Combine(root, "disc_volDesc.txt");
            var pages = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            string[] alias = ["珠樹", "新~1", "新~2", "川瀬"], names = ["珠樹", "新しい 2", "新しい 1", "川瀬"];
            var primaryOrder = new[] { 0, 1, 3, 2, 4 }; var targetOrder = new[] { 0, 1, 2, 3, 4 };
            byte[] Id(int index, bool unicode) => index == 0 ? [0] : (unicode ? Encoding.BigEndianUnicode.GetBytes(names[index - 1]) : sjis.GetBytes(alias[index - 1]));
            uint Address(int index, bool unicode) => index == 0 ? (unicode ? 32u : 24u) : unicode ? (uint)(existingLayout ? 32 + index : index == 2 ? 35 : index == 3 ? 34 : 32 + index) : (uint)(24 + index);
            byte[] Table(bool unicode, bool big, int[] order)
            {
                using var ms = new MemoryStream(); foreach (int index in order)
                { var id = Id(index, unicode); var row = new byte[8 + id.Length + (id.Length & 1)]; row[0] = (byte)id.Length;
                    if (big) { BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(2), Address(index, unicode)); BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(6), 1); }
                    else { BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(2), Address(index, unicode)); BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(6), 1); }
                    id.CopyTo(row, 8); ms.Write(row); }
                return ms.ToArray();
            }
            foreach (bool unicode in new[] { false, true })
            {
                int lba = unicode ? 17 : 16; var p = pages[lba]; p[0] = (byte)(unicode ? 2 : 1); "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1;
                Both(p.AsSpan(80), 64); Both(p.AsSpan(132), (uint)Table(unicode, false, unicode ? targetOrder : primaryOrder).Length); p[129] = p[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(140), unicode ? 21u : 20u); BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(148), unicode ? 23u : 22u);
                if (unicode) "%/@"u8.CopyTo(p.AsSpan(88)); DicJolietPrimaryExtentTests.Record(p.AsSpan(156), Address(0, unicode), 2048, true, [0]);
            }
            pages[18][0] = 255; "CD001"u8.CopyTo(pages[18].AsSpan(1)); pages[18][6] = 1;
            Table(false, false, primaryOrder).CopyTo(pages[20], 0); Table(false, true, primaryOrder).CopyTo(pages[22], 0);
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int index = 0; index <= 4; index++)
            {
                var page = pages[Address(index, false)]; int at = DicJolietPrimaryExtentTests.Record(page, Address(index, false), 2048, true, [0]);
                at += DicJolietPrimaryExtentTests.Record(page.AsSpan(at), 24, 2048, true, [1]);
                if (index == 0) { foreach (int child in targetOrder.Skip(1)) at += DicJolietPrimaryExtentTests.Record(page.AsSpan(at), Address(child, false), 2048, true, Id(child, false)); continue; }
                uint fileLba = (uint)(36 + index); byte[] bytes = Enumerable.Repeat((byte)(20 + index), 2 + index).ToArray(); bytes.CopyTo(pages[fileLba], 0);
                DicJolietPrimaryExtentTests.Record(page.AsSpan(at), fileLba, (uint)bytes.Length, false, "DATA.BIN;1"u8.ToArray());
                string relative = names[index - 1] + "/data.bin", source = Path.Combine(sources, relative.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(source)!); File.WriteAllBytes(source, bytes); File.SetLastWriteTimeUtc(source, new DateTime(1998, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                string primaryPath = "/" + Encoding.Latin1.GetString(Id(index, false)) + "/DATA.BIN;1", sha = Convert.ToHexString(SHA1.HashData(bytes));
                var entry = new SkeletonContentEntry(primaryPath, fileLba, bytes.Length, sha, null, RequiresSource: true, RecordingTime: new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: primaryPath); entries.Add(entry); matches[primaryPath] = new(entry, source, sha, false, "Joliet collision alias -> DIC primary ISO9660 record + exact unique size", relative);
            }
            File.WriteAllBytes(path, DicJolietPrimaryExtentTests.Raw(pages, mode));
            var text = new StringBuilder(); foreach (int lba in new[] { 16, 17, 18, 20, 22, 24, 25, 26, 27, 28 }) DicJolietPrimaryExtentTests.Dump(text, lba, pages[lba]); File.WriteAllText(main, text.ToString());
            var volume = new StringBuilder($"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 64\nPath Table Size: {Table(false, false, primaryOrder).Length}\nLocation of Occurrence of Path Table: 20\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (int index in primaryOrder) volume.Append($"Length of Directory Identifier: {Id(index, false).Length}\nPosition of Extent: {Address(index, false)}\nNumber of Upper Directory: 1\nDirectory Identifier: {(index == 0 ? "\0" : Encoding.Latin1.GetString(Id(index, false)))}\n\n"); File.WriteAllText(log, volume.ToString());
            var inspection = new SkeletonInspectionResult(path, log, SkeletonImageKind.Raw2352, 2352, 0, 64, entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            var importer = new DicLogImportService(); var update = await importer.ApplyMatchedJolietNamesAsync(inspection, matches, sources); Assert.True(update.Updated, string.Join("|", update.Warnings));
            if (existingLayout)
            {
                // A table-only recovery retains an independently selected record
                // order, including a multibyte order; it must not reorder records.
                var ordered = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources, false,
                    new(JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder, update.PathTableOrdering!.Value, true, JolietNameShortening.Preserve, false));
                string orderedPath = path + ".ordered";
                await importer.MaterializeJolietPreviewAsync(path, orderedPath, ordered);
                File.Move(orderedPath, path, true); update = ordered.Update;
            }
            byte[] baseline = File.ReadAllBytes(path); var expected = pages.Select(p => p.ToArray()).ToArray();
            Table(true, false, targetOrder).CopyTo(expected[21], 0); Table(true, true, targetOrder).CopyTo(expected[23], 0);
            for (int index = 0; index <= 4; index++)
            { var page = expected[Address(index, true)]; int at = DicJolietPrimaryExtentTests.Record(page, Address(index, true), 2048, true, [0]); at += DicJolietPrimaryExtentTests.Record(page.AsSpan(at), 32, 2048, true, [1]);
                if (index == 0) { foreach (int child in primaryOrder.Skip(1)) at += DicJolietPrimaryExtentTests.Record(page.AsSpan(at), Address(child, true), 2048, true, Id(child, true)); }
                else DicJolietPrimaryExtentTests.Record(page.AsSpan(at), (uint)(36 + index), (uint)(2 + index), false, Encoding.BigEndianUnicode.GetBytes("data.bin;1")); }
            byte[] target = DicJolietPrimaryExtentTests.Raw(expected, mode); Assert.NotEqual(target, baseline);
            inspection = inspection with { ExpectedImageCrc32 = Crc32.Compute(target).ToString("x8"), ExpectedImageMd5 = fault == "md5" ? new string('0', 32) : Convert.ToHexString(MD5.HashData(target)), ExpectedImageSha1 = fault == "sha1" ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(target)), DicExactMainInfoLbas = fault == "capture" ? new HashSet<long> { new[] { 21, 23, 32, 33, 34, 35, 36 }.First(lba => !baseline.AsSpan(lba * 2352, 2352).SequenceEqual(target.AsSpan(lba * 2352, 2352))) } : null };
            Assert.True(DicJolietPackedOrderRecoveryService.HasFoldedShiftJisEvidence(matches));
            var baselineHashes = await new HashCalculationService().CalculateAsync(path, new());
            var messages = new List<string>();
            var result = existingLayout
                ? await new DicPrimaryChildPathTableRecoveryService().TryRecoverAsync(inspection, path, matches, sources, update, baselineHashes, new Immediate(messages))
                : await new DicJolietPackedOrderRecoveryService().TryRecoverAsync(inspection, path, matches, sources, update, baselineHashes, new Immediate(messages));
            Assert.Equal(fault == "match", result is not null); Assert.Equal(fault == "match" ? target : baseline, File.ReadAllBytes(path));
            if (fault == "match") Assert.Contains(messages, m => existingLayout ? m.StartsWith("JOLIET CHILD TABLES:") : m.Contains("records=CaseInsensitiveShiftJisByteOrder") && m.Contains("path-table policy=PreservePrimaryRecordDirectoryOrder"));
            foreach (int lba in new[] { 16, 17, 20, 22, 24, 25, 26, 27, 28, 37, 38, 39, 40 }) Assert.Equal(baseline.AsSpan(lba * 2352, 2352).ToArray(), File.ReadAllBytes(path).AsSpan(lba * 2352, 2352).ToArray());
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> p, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(p, value); BinaryPrimitives.WriteUInt32BigEndian(p[4..], value); }
    private sealed class Immediate(List<string> messages) : IProgress<string> { public void Report(string value) => messages.Add(value); }
}
