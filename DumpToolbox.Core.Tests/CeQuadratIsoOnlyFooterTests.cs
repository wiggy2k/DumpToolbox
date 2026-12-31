using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class CeQuadratIsoOnlyFooterTests
{
    [Theory]
    [InlineData(1, DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedD454BinaryFinal, "match")]
    [InlineData(2, DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedD454BinaryFinal, "match")]
    [InlineData(1, DicCeQuadratFooterLayout.TextAtPenultimateWithExtended3C38BinaryFinal, "match")]
    [InlineData(2, DicCeQuadratFooterLayout.TextAtPenultimateWithExtended3C38BinaryFinal, "match")]
    [InlineData(1, DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedD454BinaryFinal, "wrong-md5")]
    [InlineData(1, DicCeQuadratFooterLayout.TextAtPenultimateWithExtended3C38BinaryFinal, "wrong-sha1")]
    [InlineData(2, DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedD454BinaryFinal, "capture")]
    [InlineData(2, DicCeQuadratFooterLayout.TextAtPenultimateWithExtended3C38BinaryFinal, "capture")]
    public async Task HistoricalTemplatesPreserveCaptureAndRequireEveryTargetHash(int mode, DicCeQuadratFooterLayout layout, string scenario)
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try
        {
            int user = mode == 1 ? 16 : 24;byte[] image = Image(mode, false), target = (byte[])image.Clone();
            var footer = DicDonorImageService.BuildCeQuadratFooterLayout(layout, 62, 63);
            footer.Penultimate.CopyTo(target, 62 * 2352 + user);footer.Final.CopyTo(target, 63 * 2352 + user);
            for (int n = 62; n <= 63; n++) SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(n * 2352, 2352));
            string source = Path.Combine(dir, "source.bin"), expected = Path.Combine(dir, "expected.bin");
            File.WriteAllBytes(source, image);File.WriteAllBytes(expected, target);
            var h = await new HashCalculationService().CalculateAsync(expected, new());
            var i = new SkeletonInspectionResult(source, "", SkeletonImageKind.Raw2352, 2352, 0, 64, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                ExpectedImageCrc32 = h.Hashes["CRC32"], ExpectedImageMd5 = scenario == "wrong-md5" ? new string('0', 32) : h.Hashes["MD5"],
                ExpectedImageSha1 = scenario == "wrong-sha1" ? new string('0', 40) : h.Hashes["SHA-1"],
                DicExactMainInfoLbas = scenario == "capture" ? new HashSet<long> { 63 } : []
            };
            var result = await new DicDonorImageService().TryRecoverCeQuadratFooterAsync(i, source);
            Assert.Equal(scenario == "match", result.Matched);
            if (result.Matched) Assert.Equal(layout, result.MatchedLayout);
            Assert.Equal(scenario == "match" ? target : image, File.ReadAllBytes(source));
            Assert.Empty(Directory.GetFiles(dir, "*.cequadrat-footer-candidate"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(1, "match")]
    [InlineData(2, "match")]
    [InlineData(1, "wrong-md5")]
    [InlineData(1, "wrong-sha1")]
    [InlineData(1, "capture")]
    [InlineData(1, "wrong-writer")]
    [InlineData(1, "wrong-size")]
    public async Task ExistingFooterLayoutsAlsoWorkWithoutSupplementaryNames(int mode, string scenario)
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try
        {
            const int count = 64;int user = mode == 1 ? 16 : 24;
            var image = Image(mode, scenario == "wrong-writer");
            var target = (byte[])image.Clone();CeQuadratFooterCodec.BuildTextPayload(63).CopyTo(target, 63 * 2352 + user);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(63 * 2352, 2352));
            string source = Path.Combine(dir, "source.bin"), expected = Path.Combine(dir, "expected.bin");
            File.WriteAllBytes(source, image);File.WriteAllBytes(expected, target);
            var h = await new HashCalculationService().CalculateAsync(expected, new());
            var i = new SkeletonInspectionResult(source, "", SkeletonImageKind.Raw2352, 2352, 0,
                scenario == "wrong-size" ? 65 : count, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                ExpectedImageCrc32 = h.Hashes["CRC32"], ExpectedImageMd5 = scenario == "wrong-md5" ? new string('0', 32) : h.Hashes["MD5"],
                ExpectedImageSha1 = scenario == "wrong-sha1" ? new string('0', 40) : h.Hashes["SHA-1"],
                DicExactMainInfoLbas = scenario == "capture" ? new HashSet<long> { 63 } : []
            };
            var result = await new DicDonorImageService().TryRecoverCeQuadratFooterAsync(i, source);
            Assert.Equal(scenario == "match", result.Matched);
            Assert.Equal(scenario == "match" ? target : image, File.ReadAllBytes(source));
            Assert.Empty(Directory.GetFiles(dir, "*.cequadrat-footer-candidate"));
        }
        finally { Directory.Delete(dir, true); }
    }
    private static byte[] Image(int mode, bool wrongWriter)
    {
            const int count = 64;int user = mode == 1 ? 16 : 24;
            var image = new byte[count * 2352];
            for (int n = 0; n < count; n++)
            {
                if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, new byte[2048], image.AsSpan(n * 2352, 2352));
                else SkeletonResurrectionService.BuildMode2Form1Sector(n, new byte[2048], 0, 0, 8, 0, image.AsSpan(n * 2352, 2352));
            }
            var pvd = image.AsSpan(16 * 2352 + user, 2048);pvd[0] = 1;"CD001"u8.CopyTo(pvd[1..]);pvd[6] = 1;
            Both(pvd[80..], count);pvd[120] = pvd[123] = pvd[124] = pvd[127] = 1;pvd[129] = pvd[130] = 8;
            Encoding.ASCII.GetBytes(wrongWriter ? "OTHER" : "CeQuadrat WinOnCD").CopyTo(pvd[446..]);
            Record(pvd[156..], 18, [0]);
            var end = image.AsSpan(17 * 2352 + user, 2048);end[0] = 255;"CD001"u8.CopyTo(end[1..]);end[6] = 1;
            var root = image.AsSpan(18 * 2352 + user, 2048);Record(root, 18, [0]);Record(root[34..], 18, [1]);
            for (int n = 16; n <= 18; n++) SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(n * 2352, 2352));
            return image;
    }
    private static void Both(Span<byte> bytes, uint value)
    { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    private static void Record(Span<byte> bytes, uint extent, byte[] name)
    { bytes[0] = 34;Both(bytes[2..], extent);Both(bytes[10..], 2048);bytes[25] = 2;bytes[28] = bytes[31] = 1;bytes[32] = 1;name.CopyTo(bytes[33..]); }
}
