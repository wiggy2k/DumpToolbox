using System.Security.Cryptography;
namespace DumpToolbox.Core.Tests;

public sealed class DicLoggedFilledBodyTests
{
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(0, true, false)]
    [InlineData(0, false, true)]
    public async Task FilledBodyRequiresLoggedErrorsAndPreservesHeaders(int pattern, bool wrongHash, bool protectedFrame)
    {
        string path = Path.GetTempFileName();
        try
        {
            var baseline = new byte[4 * 2352]; var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
            var payload = new byte[2048];
            for (int p = 0; p < 2048; p++) payload[p] = pattern switch { 0 => 0, 1 => 0x55, _ => (byte)(mask[p + 16] ^ 0x55) };
            for (int lba = 0; lba < 4; lba++) SkeletonResurrectionService.BuildMode1Sector(lba is 1 or 2 ? 0 : lba, payload, baseline.AsSpan(lba * 2352, 2352));
            var expected = (byte[])baseline.Clone();
            foreach (int lba in new[] { 1, 2 })
                for (int p = 16; p < 2352; p++) expected[lba * 2352 + p] = pattern switch { 0 => 0, 1 => 0x55, _ => (byte)(mask[p] ^ 0x55) };
            File.WriteAllBytes(path, baseline);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 4, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { 1, 2 },
                DicExactZeroSectorLbas = protectedFrame ? new HashSet<long> { 2 } : null,
                ExpectedImageCrc32 = Crc32.Compute(expected).ToString("x8"),
                ExpectedImageMd5 = wrongHash ? new string('0', 32) : Convert.ToHexString(MD5.HashData(expected)),
                ExpectedImageSha1 = Convert.ToHexString(SHA1.HashData(expected))
            };
            Assert.Empty(DicRawErrorRecoveryService.PreviewLoggedFilledBodies(inspection with { DicUnresolvedEccEdcMismatchLbas = null }, path, default));
            var result = await new DicRawErrorRecoveryService().TryRecoverAsync(inspection, path);
            bool matches = !wrongHash && !protectedFrame;
            Assert.Equal(matches, result is not null); Assert.Equal(matches ? expected : baseline, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }
}
