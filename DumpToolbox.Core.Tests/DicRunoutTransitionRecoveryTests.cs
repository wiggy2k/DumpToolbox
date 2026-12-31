using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicRunoutTransitionRecoveryTests
{
    [Fact]
    public void TwoBurstModelMatchesIndependentCompleteSectorVector()
    {
        var basis = new byte[2352];
        SkeletonResurrectionService.BuildMode2Form1Sector(3794, new byte[2048], 0, 0, 0, 0, basis);
        var result = CdRunoutTwoBurstModel.Generate(basis, 288, 3, 0xB4, 0xEF83, 0xD2, 0x66, true);
        Assert.Equal("72AE7945051CF32BAADA18C26AD87F3181B09BCF", Convert.ToHexString(SHA1.HashData(result)));
    }

    [Fact]
    public void SparsePrefixMatchesIndependentMode1SectorVector()
    {
        var basis = new byte[2352];
        SkeletonResurrectionService.BuildMode1Sector(40779, new byte[2048], basis);
        var result = CdRunoutTwoBurstModel.Generate(basis, 288, 3, 0xB4, 0xEF83, 0xD2, 0x66, true, sparsePrefix: true);
        Assert.Equal("0AC676505827384A006DA351F0FDD036FC05E3AD", Convert.ToHexString(SHA1.HashData(result)));
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(false, false, false, true, false, true)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false)]
    [InlineData(false, false, true, false, false, false)]
    [InlineData(false, false, false, false, true, false)]
    public async Task SearchNeedsEveryHashAndPreservesProtectedData(bool wrongSha1, bool captured, bool live, bool mode1, bool noStrongHash, bool sparsePrefix)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var baseline = new byte[40 * 2352];
            for (int lba = 0; lba < 40; lba++)
            {
                if (mode1) SkeletonResurrectionService.BuildMode1Sector(lba, new byte[2048], baseline.AsSpan(lba * 2352, 2352));
                else SkeletonResurrectionService.BuildMode2Form1Sector(lba, new byte[2048], 0, 0, 0, 0, baseline.AsSpan(lba * 2352, 2352));
            }
            var target = (byte[])baseline.Clone(); target[38 * 2352 + 15] |= 0xE0;
            if (mode1) SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(38 * 2352, 2352));
            var terminal = CdRunoutTwoBurstModel.Generate(baseline.AsSpan(39 * 2352, 2352).ToArray(), 288, 3, 0x21, 0x0123, 0x73, 0x49, true, sparsePrefix);
            terminal.CopyTo(target, 39 * 2352);
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, baseline);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 40,
                live ? [new("/live.dat", 39, 1, null, null)] : [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                DicBlockIndicatorLbas = new HashSet<long> { 38, 39 },
                DicExactRawSectorOverrides = captured ? new Dictionary<long, byte[]> { { 39, terminal } } : null,
                ExpectedImageCrc32 = Crc32.Compute(target).ToString("x8"),
                ExpectedImageMd5 = noStrongHash ? null : Convert.ToHexString(MD5.HashData(target)),
                ExpectedImageSha1 = noStrongHash ? null : wrongSha1 ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(target))
            };
            using var cancellation = new CancellationTokenSource();
            bool crcAndMd5WereVerified = false;
            var progress = new ProgressRecorder(text =>
            {
                if (wrongSha1 && text.Contains("CRC32 and MD5 match but supplied SHA-1 differs", StringComparison.Ordinal))
                { crcAndMd5WereVerified = true; cancellation.Cancel(); }
            });
            var service = new DicRunoutTransitionRecoveryService();
            if (wrongSha1)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(inspection, path, progress, cancellation.Token));
                Assert.True(crcAndMd5WereVerified);
            }
            else
            {
                var result = await service.TryRecoverAsync(inspection, path, progress);
                Assert.Equal(!(captured || live || noStrongHash), result is not null);
            }
            Assert.Equal(wrongSha1 || captured || live || noStrongHash ? baseline : target, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(root, "*.runout-transition-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class ProgressRecorder(Action<string> report) : IProgress<string>
    { public void Report(string value) => report(value); }
}
