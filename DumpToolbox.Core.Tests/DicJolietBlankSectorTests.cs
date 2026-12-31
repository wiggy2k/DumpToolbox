using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietBlankSectorTests
{
    [Theory]
    [InlineData(1, "match")][InlineData(2, "match")]
    [InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "capture")][InlineData(2, "no-strong")]
    [InlineData(1, "size")][InlineData(2, "cancel")]
    [InlineData(1, "native-window")][InlineData(2, "native-window")]
    public async Task ExactFillRetainsTheLastRecordAndAddsABlankAllocatedSector(int mode, string condition)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string image = Path.Combine(root, "baseline.bin"), sources = Path.Combine(root, "sources"), main = Path.Combine(root, "disc_mainInfo.txt"), log = Path.Combine(root, "disc_volDesc.txt");
            Directory.CreateDirectory(sources);
            bool nativeWindow = condition == "native-window";
            uint primaryRoot = nativeWindow ? 26u : 20u;
            var pages = Enumerable.Range(0, 128).Select(_ => new byte[2048]).ToArray();
            foreach (int lba in new[] { 16, 17 })
            {
                var d = pages[lba]; d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Both(d.AsSpan(80), 128); Both(d.AsSpan(132), 10); d[120] = d[123] = d[124] = d[127] = 1; d[129] = d[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), lba == 16 ? 19u : 27u); BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), lba == 16 ? 21u : 28u);
                DicJolietPrimaryExtentTests.Record(d.AsSpan(156), lba == 16 ? primaryRoot : 25u, lba == 16 || nativeWindow ? 2048u : 4096u, true, [0]); if (lba == 17) "%/@"u8.CopyTo(d.AsSpan(88));
            }
            pages[18][0] = 255; "CD001"u8.CopyTo(pages[18].AsSpan(1)); pages[18][6] = 1;
            foreach (int lba in new[] { 19, 21 })
            {
                var t = pages[lba]; t[0] = 1; t[8] = 0;
                if (lba == 19) { BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(2), primaryRoot); BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(6), 1); }
                else { BinaryPrimitives.WriteUInt32BigEndian(t.AsSpan(2), primaryRoot); BinaryPrimitives.WriteUInt16BigEndian(t.AsSpan(6), 1); }
            }
            int pos = DicJolietPrimaryExtentTests.Record(pages[primaryRoot], primaryRoot, 2048, true, [0]);
            pos += DicJolietPrimaryExtentTests.Record(pages[primaryRoot].AsSpan(pos), primaryRoot, 2048, true, [1]);
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int n = 0; n < 33; n++)
            {
                string name = $"F{n:000000}.bin", file = Path.Combine(sources, name); byte[] data = [(byte)n, 1, 2, 3]; File.WriteAllBytes(file, data); data.CopyTo(pages[50 + n], 0);
                string native = name.ToUpperInvariant(); int index = nativeWindow ? 32 - n : n;
                pos += DicJolietPrimaryExtentTests.Record(pages[primaryRoot].AsSpan(pos), (uint)(50 + index), 4, false, Encoding.ASCII.GetBytes($"F{index:000000}.BIN;1"));
                var entry = new SkeletonContentEntry("/" + native, (uint)(50 + n), 4, null, null, RequiresSource: true, RecordingTime: new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: "/" + native);
                entries.Add(entry); matches[entry.Path] = new(entry, file, "", false, "Joliet path -> DIC primary ISO9660 record + exact size", name);
            }
            File.WriteAllBytes(image, DicJolietPrimaryExtentTests.Raw(pages, mode));
            var dump = new StringBuilder(); foreach (int lba in new[] { 16, 17, 19, (int)primaryRoot, 21 }) DicJolietPrimaryExtentTests.Dump(dump, lba, pages[lba]); File.WriteAllText(main, dump.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 128\nPath Table Size: 10\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            if (nativeWindow) File.WriteAllText(log, File.ReadAllText(log).Replace("Position of Extent: 20", "Position of Extent: 26"));
            var inspection = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 128, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            var importer = new DicLogImportService();
            var normal = new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveUcs2Identifier, JolietPathTableOrdering.CaseSensitiveUcs2Identifier, true, JolietNameShortening.Preserve, false, DirectoryAllocation: JolietDirectoryAllocation.ContiguousDepthFirst);
            var initial = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources, false, normal);
            Assert.True(initial.Update.Updated, string.Join(" | ", initial.Update.Warnings));
            var before = File.ReadAllBytes(image); foreach (var patch in initial.Patches) patch.Replacement.CopyTo(before, (int)patch.Offset); File.WriteAllBytes(image, before);
            var wantedPolicy = nativeWindow ? normal with { RecordOrdering = JolietRecordOrdering.PreservePrimaryRecordOrder, PathTableOrdering = JolietPathTableOrdering.PreservePrimaryDirectoryOrder, AllocateDirectoriesInRecordOrder = true } : normal with { AppendBlankSectorAfterExactFill = true };
            var preview = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources, false, wantedPolicy);
            var expected = (byte[])before.Clone(); foreach (var patch in preview.Patches) patch.Replacement.CopyTo(expected, (int)patch.Offset);
            int user = mode == 1 ? 16 : 24, at = 25 * 2352 + user;
            Assert.Equal(nativeWindow ? 2048u : 4096u, BinaryPrimitives.ReadUInt32LittleEndian(expected.AsSpan(at + 10)));
            int last = 68 + 32 * 60; Assert.Equal(60, expected[at + last]); Assert.Equal(2048, last + expected[at + last]);
            if (nativeWindow)
            {
                Assert.Equal("F000032.bin;1", Encoding.BigEndianUnicode.GetString(expected, at + 68 + 33, expected[at + 68 + 32]));
                Assert.Equal(before.AsSpan(26 * 2352, 2352).ToArray(), expected.AsSpan(26 * 2352, 2352).ToArray());
            }
            else
            {
                Assert.Equal(before.AsSpan(at + 68, 1980).ToArray(), expected.AsSpan(at + 68, 1980).ToArray());
                Assert.All(expected.AsSpan(26 * 2352 + user, 2048).ToArray(), b => Assert.Equal(0, b));
            }
            string target = Path.Combine(root, "target.bin"); File.WriteAllBytes(target, expected);
            var wanted = await new HashCalculationService().CalculateAsync(target, new()); var baseline = await new HashCalculationService().CalculateAsync(image, new());
            inspection = inspection with { ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = condition == "md5" ? new string('0', 32) : wanted.Hashes["MD5"], ExpectedImageSha1 = condition == "sha1" ? new string('0', 40) : wanted.Hashes["SHA-1"] };
            if (condition == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 25 } };
            if (condition == "size") inspection = inspection with { SectorCount = 127 };
            if (condition == "no-strong") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            using var cancel = new CancellationTokenSource(); if (condition == "cancel") cancel.Cancel();
            var service = new DicJolietPackedOrderRecoveryService();
            if (condition == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(inspection, image, matches, sources, initial.Update, baseline, cancellationToken: cancel.Token));
            else
            {
                var actual = await service.TryRecoverAsync(inspection, image, matches, sources, initial.Update, baseline);
                Assert.Equal(condition == "match" || nativeWindow, actual is not null);
            }
            Assert.Equal(condition == "match" || nativeWindow ? expected : before, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> b, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
}
