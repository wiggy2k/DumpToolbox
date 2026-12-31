using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class OmiEofSlackTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public async Task BoundedCacheCandidatePreservesOtherTailBytesAndRequiresStrongHashes(int mode, bool wrongMd5)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        string rules = EofSlackRuleService.ExternalFilePath; byte[]? saved = File.Exists(rules) ? File.ReadAllBytes(rules) : null;
        try
        {
            if (File.Exists(rules)) File.Delete(rules); Assert.True(EofSlackRuleService.EnsureDefaultFileBesideExecutable(out _));
            int sectorSize = mode == 0 ? 2048 : 2352;
            var image = new byte[300 * sectorSize]; var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Encoding.ASCII.GetBytes("OMI_QUICKTOPIX 1.02").CopyTo(pvd, 446); Frame(image, 16, pvd, mode);
            var cache = new byte[2048]; new Random(82).NextBytes(cache); Frame(image, 164, cache, mode);
            var last = Enumerable.Repeat((byte)0xA5, 2048).ToArray(); Array.Fill(last, (byte)0x71, 0, 100); Frame(image, 292, last, mode);
            var expected = (byte[])image.Clone(); cache.AsSpan(100, 412).CopyTo(last.AsSpan(100)); Frame(expected, 292, last, mode);
            string baseline = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"); File.WriteAllBytes(baseline, image); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var entry = new SkeletonContentEntry("/LARGE.DAT", 32, 260 * 2048 + 100, null, null, RequiresSource: false);
            var inspection = new SkeletonInspectionResult(baseline, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                sectorSize, 0, 300, [entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator, hashes.Hashes["CRC32"],
                wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
            var result = await new DicEofSlackRecoveryService().TryRecoverAsync(inspection, new Dictionary<string, SkeletonSourceMatch>(), baseline);
            Assert.Equal(!wrongMd5, result is not null); Assert.Equal(wrongMd5 ? image : expected, File.ReadAllBytes(baseline));
            foreach (var skipped in new[] { entry with { DataLength = 128 * 2048 + 100 }, entry with { Extents = [new(32, 260 * 2048, 260, false), new(292, 100, 1, false)] } })
            {
                File.WriteAllBytes(baseline, image);
                Assert.Single(SkeletonResurrectionService.PreviewEofSlackCandidates(inspection with { Entries = [skipped] }, new Dictionary<string, SkeletonSourceMatch>(), baseline));
                Assert.Equal(image, File.ReadAllBytes(baseline));
            }
        }
        finally
        {
            if (saved is null) { if (File.Exists(rules)) File.Delete(rules); } else File.WriteAllBytes(rules, saved);
            Directory.Delete(root, true);
        }
    }

    private static void Frame(byte[] image, int lba, byte[] payload, int mode)
    {
        if (mode == 0) payload.CopyTo(image, lba * 2048);
        else if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payload, image.AsSpan(lba * 2352, 2352));
        else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352));
    }
}
