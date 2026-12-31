using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicScrambledRunoutRecoveryTests
{
    [Theory]
    [InlineData("valid")][InlineData("SHA-1")][InlineData("payload conflict")]
    public async Task CompleteSourceUsesKnownRunoutPayloadWithoutChangingIt(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var source = new byte[40 * 2352];
            for (int lba = 0; lba < 40; lba++) SkeletonResurrectionService.BuildMode2Form1Sector(lba, new byte[2048], 0, 0, 0, 0, source.AsSpan(lba * 2352, 2352));
            var target = source.ToArray(); target[38 * 2352 + 15] = 0xe2;
            var terminal = DicScrambledRunoutRecoveryService.BuildTerminal(source.AsSpan(39 * 2352, 2352).ToArray(), 384, 3, true);
            terminal[15] = 0xc2; terminal.CopyTo(target, 39 * 2352);
            SkeletonResurrectionService.BuildMode2Form1Sector(39, terminal.AsSpan(24, 2048), 0, 0, 0, 0, source.AsSpan(39 * 2352, 2352));
            if (scenario == "payload conflict") source[39 * 2352 + 100] ^= 1;
            string path = Path.Combine(root, "source.bin"); File.WriteAllBytes(path, source);
            var i = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 40, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, ExpectedImageCrc32: Crc32.Compute(target).ToString("x8"),
                ExpectedImageMd5: Convert.ToHexString(MD5.HashData(target)),
                ExpectedImageSha1: scenario == "SHA-1" ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(target)))
            { DicBlockIndicatorLbas = new HashSet<long> { 38, 39 } };
            var result = await DicNativeSourceRepairService.TryRecoverAsync(i, path, root, null, default);
            Assert.Equal(source, File.ReadAllBytes(path));
            if (scenario == "valid") { Assert.NotNull(result); Assert.Equal(target, File.ReadAllBytes(result.FilePath)); }
            else Assert.Null(result);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public void InterpolationHoldFadeMatchesIndependentCompleteSectorVector()
    {
        var basis = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(13597, new byte[2048], basis);
        var result = DicScrambledRunoutRecoveryService.BuildTerminal(basis, 384, 1, true); result[15] = 0xC1;
        Assert.Equal("C79B730521542278256E0D037A9C403EB8CE0054", Convert.ToHexString(SHA1.HashData(result)));
        Assert.Equal("B83DA21200000000", Convert.ToHexString(result.AsSpan(384, 8)));
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(false, false, false, false, false, true)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false)]
    [InlineData(false, false, true, false, false, false)]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(false, false, false, false, true, false)]
    public async Task RecoveryNeedsAllHashesAndUnallocatedUncapturedLoggedTail(bool wrongSha1, bool liveFile, bool captured, bool missingBlock, bool missingStrongHash, bool terminalMismatchOnly)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var baseline = new byte[40 * 2352];
            for (int lba = 0; lba < 40; lba++) SkeletonResurrectionService.BuildMode1Sector(lba, new byte[2048], baseline.AsSpan(lba * 2352, 2352));
            var target = (byte[])baseline.Clone();
            target[38 * 2352 + 15] = 0xE1; SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(38 * 2352, 2352));
            var last = DicScrambledRunoutRecoveryService.BuildTerminal(baseline.AsSpan(39 * 2352, 2352).ToArray(), 384, 1, true); last[15] = 0xC1;
            last.CopyTo(target, 39 * 2352);
            string image = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(image, baseline);
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 40,
                liveFile ? [new("/live.dat", 39, 1, null, null)] : [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                DicBlockIndicatorLbas = missingBlock ? new HashSet<long> { 39 } : terminalMismatchOnly ? new HashSet<long> { 38 } : new HashSet<long> { 38, 39 },
                DicUnresolvedEccEdcMismatchLbas = terminalMismatchOnly ? new HashSet<long> { 39 } : null,
                DicRawHeaderOverrides = terminalMismatchOnly ? new Dictionary<long, byte[]> { { 39, [0, 2, 0x39, 1] } } : null,
                DicExactRawSectorOverrides = captured ? new Dictionary<long, byte[]> { { 39, last } } : null,
                ExpectedImageCrc32 = Crc32.Compute(target).ToString("x8"),
                ExpectedImageMd5 = missingStrongHash ? null : Convert.ToHexString(MD5.HashData(target)),
                ExpectedImageSha1 = missingStrongHash ? null : wrongSha1 ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(target))
            };
            var result = await new DicScrambledRunoutRecoveryService().TryRecoverAsync(inspection, image);
            bool pass = !(wrongSha1 || liveFile || captured || missingBlock || missingStrongHash);
            Assert.Equal(pass, result is not null);
            Assert.Equal(pass ? target : baseline, File.ReadAllBytes(image));
            Assert.Empty(Directory.GetFiles(root, "*.runout-interpolation-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
}

