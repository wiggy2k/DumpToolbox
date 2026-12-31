using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietNativeLinkRecoveryTests
{
    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "capture")][InlineData(2, "unknown-native")]
    [InlineData(1, "valid-root")][InlineData(2, "nonuniform")]
    [InlineData(1, "ordinary-parent")][InlineData(2, "partial")]
    [InlineData(1, "source")][InlineData(2, "missing")]
    [InlineData(1, "no-strong")][InlineData(2, "size")]
    [InlineData(1, "cancel")][InlineData(2, "redumper")]
    public async Task NativeConsensusRepairsOnlySupplementaryLinksAndRequiresAllHashes(int mode, string fault)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string image = Path.Combine(root, "baseline.bin"), sources = Path.Combine(root, "sources"), main = Path.Combine(root, "disc_mainInfo.txt"), log = Path.Combine(root, "disc_volDesc.txt");
            var pages = DicJolietPrimaryExtentTests.Pages(true, false);
            byte[] invalid = [7, 0, 0, 124, 211, 144, 145], valid = [98, 1, 1, 0, 0, 0, 0];
            foreach (int lba in new[] { 28, 31, 33 })
            {
                pages[lba][67] = 0;
                foreach (int p in new[] { 18, 52 }) (lba == 28 && fault != "valid-root" ? invalid : valid).CopyTo(pages[lba], p);
            }
            if (fault == "nonuniform") pages[33][20] = 2;
            if (fault == "ordinary-parent") pages[33][67] = 1;
            var capture = new StringBuilder(); foreach (int lba in new[] { 16, 17, 20, 22, 28, 31, 33 }) DicJolietPrimaryExtentTests.Dump(capture, lba, pages[lba]);
            File.WriteAllText(main, capture.ToString());
            if (fault == "partial") File.WriteAllText(main, capture.ToString().Replace("07F0 : ", "XXXX : "));
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 96\nPath Table Size: 42\nLocation of Occurrence of Path Table: 20\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var d in new[] { ("\0", 28), ("WHITE_01", 31), ("WHITE_02", 33) }) File.AppendAllText(log, $"Length of Directory Identifier: {d.Item1.Length}\nLength of Extended Attribute Record: 0\nPosition of Extent: {d.Item2}\nNumber of Upper Directory: 1\nDirectory Identifier: {d.Item1}\n\n");
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var f in new[] { ("WHITE_01", "white_maroon", 50u, 4), ("WHITE_02", "white_black", 51u, 5) })
            {
                string path = Path.Combine(sources, f.Item2, "A.bin"); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                byte[] bytes = Enumerable.Repeat((byte)f.Item3, f.Item4).ToArray(); File.WriteAllBytes(path, bytes);
                var e = new SkeletonContentEntry("/" + f.Item1 + "/A.BIN", f.Item3, f.Item4, Convert.ToHexString(SHA1.HashData(bytes)), null, RequiresSource: true, RecordingTime: new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: "/" + f.Item1 + "/A.BIN");
                entries.Add(e); matches[e.Path] = new(e, path, "", false, "Joliet collision alias -> DIC primary ISO9660 record + exact unique size", f.Item2 + "/A.bin");
            }
            File.WriteAllBytes(image, DicJolietPrimaryExtentTests.Raw(pages, mode));
            var inspection = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 96, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            var importer = new DicLogImportService();
            var normal = new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveUcs2Identifier, JolietPathTableOrdering.CaseSensitiveUcs2Identifier, true, JolietNameShortening.Preserve, false);
            var first = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources, false, normal); Assert.True(first.Update.Updated);
            byte[] before = File.ReadAllBytes(image); foreach (var p in first.Patches) p.Replacement.CopyTo(before, (int)p.Offset); File.WriteAllBytes(image, before);
            var native = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources, false, normal with { RecordOrdering = JolietRecordOrdering.PreservePrimaryRecordOrder, PathTableOrdering = JolietPathTableOrdering.PreservePrimaryDirectoryOrder });
            byte[] expected = before.ToArray(); foreach (var p in native.Patches) p.Replacement.CopyTo(expected, (int)p.Offset);
            int u = mode == 1 ? 16 : 24;
            foreach (int lba in new[] { 29, 32, 34 })
            {
                int at = lba * 2352 + u; expected[at + 67] = 0;
                foreach (int offset in new[] { 18, 52 }) if (expected.AsSpan(at + offset, 7).SequenceEqual(invalid)) valid.CopyTo(expected, at + offset);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(lba * 2352, 2352));
            }
            Assert.Equal(before.AsSpan(28 * 2352, 2352).ToArray(), expected.AsSpan(28 * 2352, 2352).ToArray());
            Assert.Equal(valid, expected.AsSpan(29 * 2352 + u + 18, 7).ToArray());
            Assert.Equal(0, expected[32 * 2352 + u + 67]);
            int record = 29 * 2352 + u + 68; Assert.Equal("white_maroon", Encoding.BigEndianUnicode.GetString(expected, record + 33, expected[record + 32]));
            string target = Path.Combine(root, "target.bin"); File.WriteAllBytes(target, expected);
            var wanted = await new HashCalculationService().CalculateAsync(target, new()); var baseline = await new HashCalculationService().CalculateAsync(image, new());
            inspection = inspection with { ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = fault == "md5" ? new string('0', 32) : wanted.Hashes["MD5"], ExpectedImageSha1 = fault == "sha1" ? new string('0', 40) : wanted.Hashes["SHA-1"] };
            if (fault == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
            if (fault == "unknown-native") inspection = inspection with { CompanionPaths = [] };
            if (fault == "source") File.WriteAllBytes(matches.Values.First().SourcePath, new byte[4]);
            if (fault == "missing") matches.Remove(matches.Keys.First());
            if (fault == "no-strong") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (fault == "size") inspection = inspection with { SectorCount = 95 };
            if (fault == "redumper") inspection = inspection with { SourceKind = SkeletonSourceKind.Redumper };
            using var cancel = new CancellationTokenSource(); if (fault == "cancel") cancel.Cancel();
            var messages = new List<string>(); var sink = new Sink(messages); bool accepted = false;
            if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicJolietNativeLinkRecoveryService().TryRecoverAsync(inspection, image, matches, sources, first.Update, baseline, sink, cancel.Token));
            else if (fault == "shared") accepted = await new DicRebuildRecoveryService().TryRecoverAsync(inspection, new(image, entries.Count, 0, before.Length), matches, sources, first.Update, false, baseline, sink) == true;
            else accepted = await new DicJolietNativeLinkRecoveryService().TryRecoverAsync(inspection, image, matches, sources, first.Update, baseline, sink) is not null;
            Assert.True(accepted == (fault is "direct" or "shared"), string.Join(" | ", messages));
            Assert.Equal(accepted ? expected : before, File.ReadAllBytes(image));
            if (accepted) Assert.Contains(messages, s => s.StartsWith("JOLIET NATIVE LINKS MATCHED:"));
            Assert.Empty(Directory.GetFiles(root, "*.native-links-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private sealed class Sink(List<string> lines) : IProgress<string> { public void Report(string value) => lines.Add(value); }
}
