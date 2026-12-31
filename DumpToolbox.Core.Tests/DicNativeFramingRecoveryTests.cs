namespace DumpToolbox.Core.Tests;

public sealed class DicNativeFramingRecoveryTests
{
    [Theory]
    [InlineData("MSF", "valid")][InlineData("Mode", "valid")]
    [InlineData("flags", "valid")][InlineData("noEDC", "valid")]
    [InlineData("other mode bits", "valid")][InlineData("zero", "valid")]
    [InlineData("Q fault", "valid")][InlineData("Q fault", "MD5")]
    [InlineData("reserved", "valid")][InlineData("XA", "valid")]
    [InlineData("MSF", "MD5")][InlineData("MSF", "SHA-1")]
    [InlineData("Mode", "capture")]
    public async Task NativeFieldsComposeOnlyOnATemporaryCopyAndRequireEveryHash(string kind, string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "native-framing-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var random = new Random(357); var payload = new byte[2048]; random.NextBytes(payload);
            var source = new byte[8 * 2352];
            for (int n = 0; n < 8; n++) SkeletonResurrectionService.BuildMode1Sector(n, payload, source.AsSpan(n * 2352, 2352));
            byte[] targetFrame = source.AsSpan(3 * 2352, 2352).ToArray();
            byte[]? xa = null, reserved = null; bool noEdc = false;
            if (kind == "MSF") SkeletonResurrectionService.BuildMode1Sector(5, payload, targetFrame);
            if (kind == "Mode" || kind == "XA")
            {
                xa = kind == "XA" ? [9, 7, 0x89, 1, 9, 7, 0x89, 1] : new byte[8];
                SkeletonResurrectionService.BuildMode2Form1Sector(3, payload, xa[0], xa[1], xa[2], xa[3], targetFrame, xaSubheaderOverride: xa);
            }
            if (kind is "flags" or "other mode bits")
            {
                targetFrame[15] = kind == "flags" ? (byte)0xe1 : (byte)0x11; SkeletonResurrectionService.RebuildForm1ProtectionFields(targetFrame);
            }
            if (kind == "zero") targetFrame = new byte[2352];
            if (kind == "Q fault") { targetFrame[2350] ^= 37; targetFrame[2351] ^= 94; }
            if (kind == "reserved")
            {
                reserved = [1, 2, 3, 4, 5, 6, 7, 8]; SkeletonResurrectionService.ApplyMode1ReservedBytes(targetFrame, reserved);
            }
            if (kind == "noEDC")
            {
                var full = new byte[2324]; random.NextBytes(full); xa = [0, 0, 0x20, 0, 0, 0, 0x20, 0];
                SkeletonResurrectionService.BuildMode2Form2Sector(3, full, 0, 0, 0x20, 0, source.AsSpan(3 * 2352, 2352));
                SkeletonResurrectionService.BuildMode2Form2Sector(3, full, 0, 0, 0x20, 0, targetFrame, generateEdc: false); noEdc = true;
            }
            var expected = source.ToArray(); targetFrame.CopyTo(expected, 3 * 2352);
            string input = Path.Combine(root, "source.bin"), target = Path.Combine(root, "target.bin");
            File.WriteAllBytes(input, source); File.WriteAllBytes(target, expected);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            var i = new SkeletonInspectionResult(input, "", SkeletonImageKind.Raw2352, 2352, 0, 8, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                ExpectedImageCrc32: h.Hashes["CRC32"], ExpectedImageMd5: scenario == "MD5" ? new string('0', 32) : h.Hashes["MD5"],
                ExpectedImageSha1: scenario == "SHA-1" ? new string('0', 40) : h.Hashes["SHA-1"],
                DicRawHeaderOverrides: new Dictionary<long, byte[]> { [3] = targetFrame.AsSpan(12, 4).ToArray() },
                DicXaSubheaderOverrides: xa is null ? null : new Dictionary<long, byte[]> { [3] = xa },
                NoEdcLbas: noEdc ? new HashSet<long> { 3 } : null,
                DicExactZeroSectorLbas: kind == "zero" ? new HashSet<long> { 3 } : null,
                DicUnresolvedEccEdcMismatchLbas: kind == "Q fault" ? new HashSet<long> { 3 } : null,
                DicExactRawSectorOverrides: scenario == "capture" ? new Dictionary<long, byte[]> { [3] = source.AsSpan(3 * 2352, 2352).ToArray() } : null)
            { DicMode1ReservedOverrides = reserved is null ? new Dictionary<long, byte[]>() : new Dictionary<long, byte[]> { [3] = reserved } };
            var result = await DicNativeSourceRepairService.TryRecoverAsync(i, input, root, null, default);
            Assert.Equal(source, File.ReadAllBytes(input));
            if (scenario == "valid") { Assert.NotNull(result); Assert.Equal(expected, File.ReadAllBytes(result.FilePath)); File.Delete(result.FilePath); }
            else Assert.Null(result);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Form2PayloadCannotBeTruncatedToForm1()
    {
        var data = new byte[2324]; data[2300] = 39; var frame = new byte[2352];
        SkeletonResurrectionService.BuildMode2Form2Sector(0, data, 0, 0, 0x20, 0, frame);
        var i = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352, 2352, 0, 1, [], "", 0, 0,
            DicRawHeaderOverrides: new Dictionary<long, byte[]> { [0] = [0, 2, 0, 1] });
        Assert.Null(DicNativeFramingRecovery.Reframe(i, 0, frame));
    }
}
