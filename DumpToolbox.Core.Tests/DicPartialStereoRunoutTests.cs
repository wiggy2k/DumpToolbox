namespace DumpToolbox.Core.Tests;

public sealed class DicPartialStereoRunoutTests
{
    [Theory]
    [InlineData("valid")][InlineData("MD5")][InlineData("SHA-1")]
    [InlineData("missing native")][InlineData("payload conflict")][InlineData("earlier payload conflict")][InlineData("capture")][InlineData("CRC only")]
    public async Task KnownPayloadAndNativeFaultsConstrainErasureRecoveryAndEveryHashMustMatch(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "partial-stereo-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int sectors = 24;
            var source = new byte[sectors * 2352];
            for (int n = 0; n < sectors; n++) SkeletonResurrectionService.BuildMode2Form1Sector(n, new byte[2048], 0, 0, 0, 0, source.AsSpan(n * 2352, 2352));
            var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
            var payload = mask.AsSpan(24, 2048).ToArray();
            SkeletonResurrectionService.BuildMode2Form1Sector(23, payload, 0, 0, 0, 0, source.AsSpan(23 * 2352, 2352));
            var expected = source.ToArray(); expected[22 * 2352 + 15] = 0xe2;
            var last = DicPartialStereoRunoutRecoveryService.BuildTerminal(source.AsSpan(23 * 2352, 2352).ToArray(), -4177, unchecked((short)0x91ff), 0x3700);
            last[15] = 0xc2; last.CopyTo(expected, 23 * 2352);
            Assert.Equal(payload, last.AsSpan(24, 2048).ToArray());
            if (scenario == "payload conflict") source[23 * 2352 + 2050] ^= 1;
            if (scenario == "earlier payload conflict") source[23 * 2352 + 324] ^= 1;
            string input = Path.Combine(root, "source.bin"), target = Path.Combine(root, "expected.bin"); File.WriteAllBytes(input, source); File.WriteAllBytes(target, expected);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            var i = new SkeletonInspectionResult(input, "", SkeletonImageKind.Raw2352, 2352, 0, sectors, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, ExpectedImageCrc32: h.Hashes["CRC32"],
                ExpectedImageMd5: scenario == "CRC only" ? null : scenario == "MD5" ? new string('0', 32) : h.Hashes["MD5"],
                ExpectedImageSha1: scenario == "CRC only" ? null : scenario == "SHA-1" ? new string('0', 40) : h.Hashes["SHA-1"],
                DicExactRawSectorOverrides: scenario == "capture" ? new Dictionary<long, byte[]> { [23] = source.AsSpan(23 * 2352, 2352).ToArray() } : null)
            { DicBlockIndicatorLbas = scenario == "missing native" ? [] : new HashSet<long> { 22, 23 } };
            var result = await DicNativeSourceRepairService.TryRecoverAsync(i, input, root, null, default);
            Assert.Equal(source, File.ReadAllBytes(input));
            if (scenario == "valid") { Assert.NotNull(result); Assert.Equal(expected, File.ReadAllBytes(result.FilePath)); }
            else Assert.Null(result);
        }
        finally { Directory.Delete(root, true); }
    }
}
