using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicCeQuadratAllocationFooterRecoveryTests
{
    [Theory]
    [InlineData(1, 0, "direct")][InlineData(2, 0, "direct")]
    [InlineData(1, 1, "direct")][InlineData(2, 1, "direct")]
    [InlineData(1, 2, "direct")][InlineData(2, 3, "direct")][InlineData(1, 4, "direct")]
    [InlineData(1, 0, "padding")][InlineData(2, 0, "padding")]
    [InlineData(1, 0, "shared")][InlineData(2, 0, "shared")]
    [InlineData(1, 0, "crc")][InlineData(1, 0, "md5")][InlineData(2, 0, "sha1")]
    [InlineData(1, 0, "no-strong")][InlineData(2, 0, "native")][InlineData(1, 0, "partial-native")]
    [InlineData(1, 0, "captured")][InlineData(2, 0, "known-zero")][InlineData(1, 0, "raw-override")]
    [InlineData(2, 0, "fault")][InlineData(1, 0, "reserved")][InlineData(2, 0, "no-edc")]
    [InlineData(1, 0, "block")][InlineData(2, 0, "nonblank")][InlineData(1, 0, "header")]
    [InlineData(2, 0, "ecc")][InlineData(1, 0, "wrong-writer")][InlineData(2, 0, "kind")]
    [InlineData(1, 0, "size")][InlineData(2, 0, "extent")][InlineData(1, 0, "empty")]
    [InlineData(2, 0, "volume")][InlineData(1, 0, "native-change")][InlineData(2, 0, "cancel")]
    public async Task UsesNativeAllocationEndAndPreservesEveryHashAndEvidenceGuard(int mode, int footer, string fault)
    {
        string root = Path.Combine(Path.GetTempPath(), "ceq-allocation-footer-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int end = 52; var pages = DicJolietPrimaryExtentTests.Pages(true, marker: false);
            Encoding.ASCII.GetBytes(fault == "wrong-writer" ? "OTHER" : "CeQuadrat WinOnCD").CopyTo(pages[16], 446);
            if (fault == "volume") BinaryPrimitives.WriteUInt32LittleEndian(pages[16].AsSpan(80), 52);
            var targetPages = pages.Select(p => p.ToArray()).ToArray(); CeQuadratFooterCodec.BuildTextPayload(end).CopyTo(targetPages[end], 0);
            if (footer > 0) CeQuadratFooterCodec.BuildBinaryPayload(end + 1, (CeQuadratBinaryFooterVariant)(footer - 1)).CopyTo(targetPages[end + 1], 0);
            if (fault == "padding") targetPages[29][68 + 33 + 22] = 1;
            byte[] target = DicJolietPrimaryExtentTests.Raw(targetPages, mode);
            if (fault == "nonblank") pages[end][100] = 3;
            byte[] before = DicJolietPrimaryExtentTests.Raw(pages, mode);
            if (fault == "header") before[end * 2352 + 12] ^= 1;
            if (fault == "ecc") before[end * 2352 + 2249] ^= 1;
            string image = Path.Combine(root, "baseline.bin"), main = Path.Combine(root, "disc_mainInfo.txt");
            var log = new StringBuilder("========== Check Volume Descriptor ==========\n");
            DicJolietPrimaryExtentTests.Dump(log, 16, fault == "partial-native" ? pages[16][..1024] : pages[16]);
            if (fault == "known-zero") DicJolietPrimaryExtentTests.Dump(log, end, pages[end]);
            File.WriteAllText(main, log.ToString()); File.WriteAllBytes(image, target);
            var expected = await new HashCalculationService().CalculateAsync(image, new()); File.WriteAllBytes(image, before);
            var baseline = await new HashCalculationService().CalculateAsync(image, new());
            var i = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 96,
                [new("/A", 50, 4, null, null), new("/B", 51, 5, null, null)], "", 2, 0, SkeletonSourceKind.DiscImageCreator,
                expected.Hashes["CRC32"], expected.Hashes["MD5"], expected.Hashes["SHA-1"], CompanionPaths: [main]);
            if (fault == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
            if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
            if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
            if (fault == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (fault == "native") i = i with { CompanionPaths = [] };
            if (fault == "captured") i = i with { DicExactMainInfoLbas = new HashSet<long> { end } };
            if (fault == "raw-override") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [end] = before.AsSpan(end * 2352, 2352).ToArray() } };
            if (fault == "fault") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { end } };
            if (fault == "reserved") i = i with { DicMode1ReservedOverrides = new Dictionary<long, byte[]> { [end] = new byte[8] } };
            if (fault == "no-edc") i = i with { NoEdcLbas = new HashSet<long> { end } };
            if (fault == "block") i = i with { DicBlockIndicatorLbas = new HashSet<long> { end } };
            if (fault == "kind") i = i with { SourceKind = SkeletonSourceKind.Redumper };
            if (fault == "size") i = i with { SectorCount = 97 };
            if (fault == "extent") i = i with { Entries = [new("/A", 95, 4096, null, null)] };
            if (fault == "empty") i = i with { Entries = [] };
            bool reached = false; var messages = new List<string>(); using var stop = new CancellationTokenSource();
            var progress = new Callback(message => { messages.Add(message); if (!message.StartsWith("ALLOCATION FOOTER: Testing")) return; reached = true;
                if (fault == "native-change") File.Delete(main);
                if (fault == "cancel") stop.Cancel(); });
            bool accept = fault is "direct" or "padding" or "shared";
            var service = new DicCeQuadratAllocationFooterRecoveryService();
            if (fault == "shared") Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i, new(image, 2, 0, before.Length),
                new Dictionary<string, SkeletonSourceMatch>(), root, new(false, 0, 0, 0, "no naming changes", []), false, baseline, progress));
            else if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(i, image, baseline, progress, stop.Token));
            else Assert.True(accept == (await service.TryRecoverAsync(i, image, baseline, progress) is not null), string.Join(" | ", messages));
            Assert.Equal(accept ? target : before, File.ReadAllBytes(image));
            if (fault is "native-change" or "cancel") Assert.True(reached);
            Assert.Empty(Directory.GetFiles(root, "*.allocation-footer-trial"));
            Assert.Empty(Directory.GetFiles(root, "*.cequadrat-padding-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private sealed class Callback(Action<string> callback) : IProgress<string> { public void Report(string value) => callback(value); }
}
