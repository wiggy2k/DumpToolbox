namespace DumpToolbox.Core.Tests;

public sealed class DicRotatedBlankRunoutTests
{
    [Theory]
    [InlineData(768, 2064, "valid")][InlineData(1096, 2064, "valid")][InlineData(1136, 2248, "valid")]
    [InlineData(1096, 2064, "closing mode0")]
    [InlineData(1096, 2064, "MD5")][InlineData(1096, 2064, "SHA-1")]
    [InlineData(1096, 2064, "missing native")][InlineData(1096, 2064, "payload conflict")]
    [InlineData(1096, 2064, "capture")][InlineData(1096, 2064, "CRC only")]
    public async Task InfersShiftFromSuppliedPayloadProtectsCapturesAndRequiresEveryHash(int shift, int transition, string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "rotated-cd-tail-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            byte[] EncodedStreamFrame(int lba)
            {
                var stream = new byte[4704];
                for (int n = 0; n < 2; n++)
                {
                    var raw = new byte[2352];
                    if (scenario == "closing mode0" && lba == 23 && n == 1) SkeletonResurrectionService.BuildMode0Sector(lba + n, raw);
                    else SkeletonResurrectionService.BuildMode1Sector(lba + n, new byte[2048], raw);
                    CdPregapScrambleService.ScrambleSectorInPlace(raw); Buffer.BlockCopy(raw, 0, stream, n * 2352, 2352);
                }
                return stream.AsSpan(shift, 2352).ToArray();
            }
            const int sectors = 24, first = 21;
            var source = new byte[sectors * 2352];
            for (int n = 0; n < sectors; n++) SkeletonResurrectionService.BuildMode1Sector(n, new byte[2048], source.AsSpan(n * 2352, 2352));
            var finalFilePayload = new byte[2048]; new Random(891).NextBytes(finalFilePayload);
            SkeletonResurrectionService.BuildMode1Sector(first - 1, finalFilePayload, source.AsSpan((first - 1) * 2352, 2352));
            var expected = source.ToArray(); var headers = new Dictionary<long, byte[]>();
            for (int n = first; n < sectors; n++)
            {
                var raw = EncodedStreamFrame(n); raw.CopyTo(expected, n * 2352);
                headers[n] = raw.AsSpan(12, scenario == "missing native" && n == sectors - 1 ? 4 : 3).ToArray();
                SkeletonResurrectionService.BuildMode1Sector(n, raw.AsSpan(24, 2048), source.AsSpan(n * 2352, 2352));
            }
            var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
            var fragment = EncodedStreamFrame(first - 1);
            for (int p = transition; p < 2352; p++) expected[(first - 1) * 2352 + p] = (byte)(fragment[p] ^ mask[p]);
            if (scenario == "payload conflict")
            {
                source[(first + 1) * 2352 + 52] ^= 1;
                SkeletonResurrectionService.RebuildForm1ProtectionFields(source.AsSpan((first + 1) * 2352, 2352));
            }
            string path = Path.Combine(root, "source.bin"), target = Path.Combine(root, "target.bin"); File.WriteAllBytes(path, source); File.WriteAllBytes(target, expected);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            var i = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, sectors, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, ExpectedImageCrc32: h.Hashes["CRC32"],
                ExpectedImageMd5: scenario == "CRC only" ? null : scenario == "MD5" ? new string('0', 32) : h.Hashes["MD5"],
                ExpectedImageSha1: scenario == "CRC only" ? null : scenario == "SHA-1" ? new string('0', 40) : h.Hashes["SHA-1"],
                DicRawHeaderOverrides: headers, DicUnresolvedEccEdcMismatchLbas: new HashSet<long> { first - 1 },
                DicExactRawSectorOverrides: scenario == "capture" ? new Dictionary<long, byte[]> { [sectors - 1] = source.AsSpan((sectors - 1) * 2352, 2352).ToArray() } : null);
            var result = await DicNativeSourceRepairService.TryRecoverAsync(i, path, root, null, default);
            Assert.Equal(source, File.ReadAllBytes(path));
            if (scenario is "valid" or "closing mode0") { Assert.NotNull(result); Assert.Equal(expected, File.ReadAllBytes(result.FilePath)); }
            else Assert.Null(result);
        }
        finally { Directory.Delete(root, true); }
    }
}
