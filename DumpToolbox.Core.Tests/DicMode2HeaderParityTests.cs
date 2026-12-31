namespace DumpToolbox.Core.Tests;

public sealed class DicMode2HeaderParityTests
{
    [Theory]
    [InlineData("valid")][InlineData("MD5")][InlineData("internal gap")][InlineData("missing XA")]
    public async Task FileOnlyZeroTailIsAnExplicitWholeHashVerifiedHypothesis(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "mode2-zero-tail-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            long lba = scenario == "internal gap" ? 1 : 2;
            var source = new byte[3 * 2352];
            for (int n = 0; n < 3; n++) SkeletonResurrectionService.BuildMode2Form1Sector(n, new byte[2048], 0, 0, 0, 0, source.AsSpan(n * 2352, 2352));
            var expected = source.ToArray(); CdRawSectorCodec.GenerateEcc(expected.AsSpan((int)lba * 2352, 2352), false);
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, source);
            var i = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 3, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, ExpectedImageCrc32: Crc32.Compute(expected).ToString("x8"),
                ExpectedImageMd5: scenario == "MD5" ? new string('0', 32) : Convert.ToHexString(System.Security.Cryptography.MD5.HashData(expected)),
                ExpectedImageSha1: Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(expected)),
                DicUnresolvedEccEdcMismatchLbas: new HashSet<long> { lba },
                DicXaSubheaderOverrides: scenario == "missing XA" ? null : new Dictionary<long, byte[]> { [lba] = new byte[8] });
            var result = await new DicRawErrorRecoveryService().TryRecoverAsync(i, path);
            bool pass = scenario == "valid";
            Assert.Equal(pass, result is not null); Assert.Equal(pass ? expected : source, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(root, "*.raw-error-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("valid")][InlineData("MD5")][InlineData("files only")]
    public async Task HeaderInclusiveFaultParityPreservesPayloadAndRequiresEveryHash(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "mode2-header-parity-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var source = new byte[3 * 2352]; var payload = new byte[2048]; new Random(737).NextBytes(payload);
            for (int lba = 0; lba < 3; lba++) SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 0, 0, source.AsSpan(lba * 2352, 2352));
            var expected = source.ToArray(); CdRawSectorCodec.GenerateEcc(expected.AsSpan(2 * 2352, 2352), false);
            string input = Path.Combine(root, "source.bin"), target = Path.Combine(root, "expected.bin");
            File.WriteAllBytes(input, source); File.WriteAllBytes(target, expected);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            var i = new SkeletonInspectionResult(input, "", SkeletonImageKind.Raw2352, 2352, 0, 3, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, ExpectedImageCrc32: h.Hashes["CRC32"],
                ExpectedImageMd5: scenario == "MD5" ? new string('0', 32) : h.Hashes["MD5"], ExpectedImageSha1: h.Hashes["SHA-1"],
                DicUnresolvedEccEdcMismatchLbas: new HashSet<long> { 2 }, DicXaSubheaderOverrides: new Dictionary<long, byte[]> { [2] = new byte[8] });
            if (scenario == "files only")
            { Assert.Null(await new DicRawErrorRecoveryService().TryRecoverAsync(i, input)); Assert.Equal(source, File.ReadAllBytes(input)); }
            else
            {
                var result = await DicNativeSourceRepairService.TryRecoverAsync(i, input, root, null, default);
                Assert.Equal(source, File.ReadAllBytes(input));
                if (scenario == "valid") { Assert.NotNull(result); Assert.Equal(expected, File.ReadAllBytes(result.FilePath)); }
                else Assert.Null(result);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
