namespace DumpToolbox.Core.Tests;

public sealed class DicTerminalScrambleTests
{
    [Theory]
    [InlineData("valid")][InlineData("MD5")][InlineData("MSF")][InlineData("files only")]
    public async Task TerminalTransitionRequiresNativeMsfCompletePayloadAndEveryHash(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "terminal-cd-format-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = new byte[24 * 2352]; var expected = new byte[source.Length];
            var random = new Random(7119); var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
            for (int lba = 0; lba < 24; lba++)
            {
                var payload = new byte[2048]; random.NextBytes(payload);
                var frame = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(lba, payload, frame);
                if (lba == 22) for (int n = 2350; n < 2352; n++) frame[n] ^= mask[n];
                if (lba == 23) CdPregapScrambleService.ScrambleSectorInPlace(frame);
                frame.CopyTo(expected, lba * 2352);
                SkeletonResurrectionService.BuildMode1Sector(lba, frame.AsSpan(16, 2048), source.AsSpan(lba * 2352, 2352));
            }
            string input = Path.Combine(root, "source.bin"), target = Path.Combine(root, "expected.bin");
            File.WriteAllBytes(input, source); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            byte[] msf = expected.AsSpan(23 * 2352 + 12, 4).ToArray(); msf[3] = 1;
            if (scenario == "MSF") msf[0] ^= 1;
            var i = new SkeletonInspectionResult(input, "", SkeletonImageKind.Raw2352, 2352, 0, 24, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, ExpectedImageCrc32: hashes.Hashes["CRC32"],
                ExpectedImageMd5: scenario == "MD5" ? new string('0', 32) : hashes.Hashes["MD5"],
                ExpectedImageSha1: hashes.Hashes["SHA-1"],
                DicUnresolvedEccEdcMismatchLbas: new HashSet<long> { 22, 23 },
                DicRawHeaderOverrides: new Dictionary<long, byte[]> { [23] = msf });
            if (scenario == "files only")
            {
                Assert.Null(await new DicRawErrorRecoveryService().TryRecoverAsync(i, input));
                Assert.Equal(source, File.ReadAllBytes(input));
            }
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
