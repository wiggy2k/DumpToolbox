using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicDescriptorPaddingRecoveryTests
{
    [Theory][InlineData(1, false)][InlineData(2, false)][InlineData(1, true)]
    public async Task TestsNoncontiguousSubsetsOfTheCompleteBoundedPaddingWindow(int mode, bool wrongMd5)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-descriptor-subset-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var original = DicJolietPrimaryExtentTests.Pages(false, marker: false); var pages = original.Select(p => p.ToArray()).ToArray();
            pages[17] = original[18].ToArray(); foreach (int lba in new[] { 18, 19, 20, 21 }) pages[lba].AsSpan().Clear();
            pages[22] = original[20].ToArray(); pages[24] = original[22].ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pages[16].AsSpan(140), 22);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pages[16].AsSpan(148), 24);
            var targetPages = pages.Select(p => p.ToArray()).ToArray(); pages[17].CopyTo(targetPages[18], 0); pages[17].CopyTo(targetPages[20], 0);
            string image = Path.Combine(root, "baseline.bin"), main = Path.Combine(root, "disc_mainInfo.txt");
            byte[] before = DicJolietPrimaryExtentTests.Raw(pages, mode), expected = DicJolietPrimaryExtentTests.Raw(targetPages, mode);
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n"); DicJolietPrimaryExtentTests.Dump(text, 16, pages[16]); File.WriteAllText(main, text.ToString());
            File.WriteAllBytes(image, expected); var target = await new HashCalculationService().CalculateAsync(image, new());
            File.WriteAllBytes(image, before); var baseline = await new HashCalculationService().CalculateAsync(image, new());
            var i = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 96, [new("/A", 50, 4, null, null)], "", 1, 0,
                SkeletonSourceKind.DiscImageCreator, target.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : target.Hashes["MD5"], target.Hashes["SHA-1"], CompanionPaths: [main]);
            Assert.Equal(!wrongMd5, await new DicDescriptorPaddingRecoveryService().TryRecoverAsync(i, image, baseline) is not null);
            Assert.Equal(wrongMd5 ? before : expected, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")][InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "crc")][InlineData(2, "md5")][InlineData(1, "sha1")][InlineData(2, "no-strong")]
    [InlineData(1, "native")][InlineData(2, "captured")][InlineData(1, "raw-override")][InlineData(2, "no-edc")]
    [InlineData(1, "fault")][InlineData(2, "block")][InlineData(1, "live")][InlineData(2, "ecc")]
    [InlineData(1, "nonblank")][InlineData(2, "header")][InlineData(1, "terminator")]
    [InlineData(2, "kind")][InlineData(1, "base")][InlineData(2, "size")]
    [InlineData(1, "native-change")][InlineData(2, "cancel")]
    public async Task CanonicalDescriptorPaddingRequiresNativeEvidenceSafeBytesAndEveryHash(int mode, string fault)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-descriptor-padding-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var pages = DicJolietPrimaryExtentTests.Pages(false, marker: false); var targetPages = pages.Select(p => p.ToArray()).ToArray();
            pages[18].CopyTo(targetPages[19], 0); byte[] target = DicJolietPrimaryExtentTests.Raw(targetPages, mode);
            string image = Path.Combine(root, "baseline.bin"), main = Path.Combine(root, "disc_mainInfo.txt");
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n"); DicJolietPrimaryExtentTests.Dump(text, 16, pages[16]); File.WriteAllText(main, text.ToString());
            if (fault == "nonblank") pages[19][100] = 1;
            if (fault == "terminator") pages[18][100] = 1;
            byte[] before = DicJolietPrimaryExtentTests.Raw(pages, mode);
            if (fault == "header") before[19 * 2352 + 12] ^= 1;
            if (fault == "ecc") before[19 * 2352 + 2249] ^= 1;
            File.WriteAllBytes(image, target); var expected = await new HashCalculationService().CalculateAsync(image, new());
            File.WriteAllBytes(image, before); var baseline = await new HashCalculationService().CalculateAsync(image, new());
            var i = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 96,
                [new("/A.BIN", 50, 4, null, null)], "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                expected.Hashes["CRC32"], expected.Hashes["MD5"], expected.Hashes["SHA-1"], CompanionPaths: [main]);
            if (fault == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
            if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
            if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
            if (fault == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (fault == "native") i = i with { CompanionPaths = [] };
            if (fault == "captured") i = i with { DicExactMainInfoLbas = new HashSet<long> { 19 } };
            if (fault == "raw-override") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [19] = before.AsSpan(19 * 2352, 2352).ToArray() } };
            if (fault == "no-edc") i = i with { NoEdcLbas = new HashSet<long> { 19 } };
            if (fault == "fault") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { 19 } };
            if (fault == "block") i = i with { DicBlockIndicatorLbas = new HashSet<long> { 19 } };
            if (fault == "live") i = i with { Entries = [new("/live", 19, 1, null, null)] };
            if (fault == "kind") i = i with { SourceKind = SkeletonSourceKind.Redumper };
            if (fault == "base") i = i with { BaseLba = 1 };
            if (fault == "size") i = i with { SectorCount = 97 };
            using var stop = new CancellationTokenSource(); var messages = new List<string>(); bool reached = false;
            var progress = new Callback(s => { messages.Add(s); if (!s.StartsWith("DESCRIPTOR PADDING: Testing")) return; reached = true;
                if (fault == "cancel") stop.Cancel();
                if (fault == "native-change") File.WriteAllText(main, File.ReadAllText(main).Replace("0050 : 60 00 00 00 00 00 00 60", "0050 : 61 00 00 00 00 00 00 61")); });
            var service = new DicDescriptorPaddingRecoveryService(); bool success = fault is "direct" or "shared";
            if (fault == "shared") Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i, new(image, 1, 0, before.Length),
                new Dictionary<string, SkeletonSourceMatch>(), root, new(false, 0, 0, 0, "no name change", []), false, baseline, progress));
            else if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(i, image, baseline, progress, stop.Token));
            else Assert.Equal(success, await service.TryRecoverAsync(i, image, baseline, progress) is not null);
            Assert.Equal(success ? target : before, File.ReadAllBytes(image));
            if (fault is "native-change" or "cancel") Assert.True(reached);
            Assert.Empty(Directory.GetFiles(root, "*.descriptor-padding-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private sealed class Callback(Action<string> callback) : IProgress<string> { public void Report(string value) => callback(value); }
}
