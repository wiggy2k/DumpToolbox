using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicDataPaddingFillRecoveryTests
{
    [Theory]
    [InlineData(false, 1, "direct")][InlineData(false, 0x5e, "direct")][InlineData(true, 0xff, "direct")]
    [InlineData(false, 0x5e, "shared")][InlineData(true, 0xff, "mixed-marker")]
    [InlineData(false, 0x5e, "retained-capture")][InlineData(false, 0x5e, "header-only")]
    [InlineData(false, 0x73, "interior")][InlineData(false, 0x73, "short-unused")]
    [InlineData(false, 0x5e, "crc")][InlineData(true, 0xff, "md5")][InlineData(false, 0x5e, "sha1")]
    [InlineData(false, 0x5e, "no-strong")][InlineData(false, 0x5e, "native")]
    [InlineData(false, 0x5e, "capture")][InlineData(false, 0x5e, "fault")][InlineData(false, 0x5e, "reserved")]
    [InlineData(false, 0x5e, "no-edc")][InlineData(false, 0x5e, "block")]
    [InlineData(false, 0x5e, "header")][InlineData(false, 0x5e, "ecc")]
    [InlineData(false, 0x5e, "nonblank-prefix")][InlineData(false, 0x5e, "nonblank-tail")]
    [InlineData(false, 0x5e, "mode2")][InlineData(false, 0x5e, "kind")][InlineData(false, 0x5e, "size")]
    [InlineData(false, 0x5e, "native-change")][InlineData(false, 0x5e, "cancel")]
    public async Task RetainsTrailingPaddingAndUsesLinearScreensBeforeEveryHashVerification(bool large, int fill, string fault)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-data-padding-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int count = fault == "short-unused" ? 183 : large ? 1024 : 512, end = large ? (count - 150) / 16 * 16 : count - 150;
            int first = large ? 52 + 155 : end - 3, mode = fault == "mode2" ? 2 : 1;
            if (fault == "interior") { first = 170; end = 190; }
            if (fault == "short-unused") { first = 100; end = 110; }
            var old = DicJolietPrimaryExtentTests.Pages(false, marker: false); var pages = Enumerable.Range(0, count).Select(n => n < old.Length ? old[n].ToArray() : new byte[2048]).ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(pages[16].AsSpan(80), (uint)count); BinaryPrimitives.WriteUInt32BigEndian(pages[16].AsSpan(84), (uint)count);
            var expectedPages = pages.Select(p => p.ToArray()).ToArray(); for (int n = first; n < end; n++) expectedPages[n].AsSpan().Fill((byte)fill);
            if (fault == "nonblank-prefix") pages[100][0] = expectedPages[100][0] = 1;
            if (fault == "nonblank-tail") pages[count - 2][0] = expectedPages[count - 2][0] = 1;
            byte[] Raw(byte[][] p)
            {
                var result = new byte[count * 2352]; for (int n = 0; n < count; n++)
                { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, p[n], result.AsSpan(n * 2352, 2352));
                  else SkeletonResurrectionService.BuildMode2Form1Sector(n, p[n], 0, 0, 8, 0, result.AsSpan(n * 2352, 2352)); }
                if (fault == "mixed-marker") SkeletonResurrectionService.BuildMode2Form1Sector(count - 4, new byte[2048], 0, 0, 0, 0, result.AsSpan((count - 4) * 2352, 2352));
                return result;
            }
            byte[] before = Raw(pages), expected = Raw(expectedPages); string image = Path.Combine(root, "baseline.bin"), main = Path.Combine(root, "disc_mainInfo.txt");
            if (fault == "header") before[first * 2352 + 12] ^= 1;
            if (fault == "ecc") before[first * 2352 + 2249] ^= 1;
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n"); DicJolietPrimaryExtentTests.Dump(text, 16, pages[16]); File.WriteAllText(main, text.ToString());
            File.WriteAllBytes(image, expected); var target = await new HashCalculationService().CalculateAsync(image, new());
            File.WriteAllBytes(image, before); var baseline = await new HashCalculationService().CalculateAsync(image, new());
            var i = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, count,
                [new("/A", 50, 4, null, null), new("/B", 51, 5, null, null)], "", 2, 0, SkeletonSourceKind.DiscImageCreator,
                target.Hashes["CRC32"], target.Hashes["MD5"], target.Hashes["SHA-1"], CompanionPaths: [main]);
            if (fault == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
            if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
            if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
            if (fault == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (fault == "native") i = i with { CompanionPaths = [] };
            if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { first } };
            if (fault == "retained-capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { count - 1 } };
            if (fault == "header-only") i = i with { DicRawHeaderOverrides = new Dictionary<long, byte[]> { [first] = before.AsSpan(first * 2352 + 12, 4).ToArray() } };
            if (fault == "fault") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { first } };
            if (fault == "reserved") i = i with { DicMode1ReservedOverrides = new Dictionary<long, byte[]> { [first] = new byte[8] } };
            if (fault == "no-edc") i = i with { NoEdcLbas = new HashSet<long> { first } };
            if (fault == "block") i = i with { DicBlockIndicatorLbas = new HashSet<long> { first } };
            if (fault == "kind") i = i with { SourceKind = SkeletonSourceKind.Redumper };
            if (fault == "size") i = i with { SectorCount = count + 1 };
            using var stop = new CancellationTokenSource(); var messages = new List<string>(); bool reached = false;
            var progress = new Callback(s => { messages.Add(s); if (!s.StartsWith("DATA PADDING: Testing")) return; reached = true;
                if (fault == "cancel") stop.Cancel();
                if (fault == "native-change") File.WriteAllText(main, File.ReadAllText(main).Replace("0050 : 00 02 00 00 00 00 02 00", "0050 : 01 02 00 00 00 00 02 01")); });
            bool success = fault is "direct" or "shared" or "mixed-marker" or "retained-capture" or "header-only" or "interior" or "short-unused";
            var service = new DicDataPaddingFillRecoveryService();
            if (fault == "shared") Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i, new(image, 2, 0, before.Length),
                new Dictionary<string, SkeletonSourceMatch>(), root, new(false, 0, 0, 0, "no naming change", []), false, baseline, progress));
            else if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(i, image, baseline, progress, stop.Token));
            else Assert.True(success == (await service.TryRecoverAsync(i, image, baseline, progress) is not null), string.Join(" | ", messages));
            Assert.Equal(success ? expected : before, File.ReadAllBytes(image));
            if (fault is "native-change" or "cancel") Assert.True(reached);
            if (success && fault != "shared") { Assert.InRange(service.Materializations, 1, 4); Assert.True(service.CrcScreens > 255); }
            Assert.Empty(Directory.GetFiles(root, "*.data-padding-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private sealed class Callback(Action<string> callback) : IProgress<string> { public void Report(string value) => callback(value); }
}
