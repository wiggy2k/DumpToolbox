using System.Buffers.Binary;
using System.Security.Cryptography;
namespace DumpToolbox.Core.Tests;
public sealed class Iso2BinScrambledRunoutTests
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    public async Task DerivesRunoutWithoutReferenceBytesAndRequiresStrongHashes(bool mode2, bool fade, bool wrongHash, bool retainedLoggedFraming)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            byte[] source = Build(mode2, false, fade), expected = Build(mode2, true, fade);
            string path = Path.Combine(root, "raw.bin"); File.WriteAllBytes(path, source);
            var target = new HashTarget(expected.Length, Crc32.Compute(expected),
                wrongHash ? new string('0', 32) : Convert.ToHexString(MD5.HashData(expected)), Sha1: Convert.ToHexString(SHA1.HashData(expected)));
            bool matched = await Iso2BinService.TryMatchScrambledRunoutAsync(path, 22, mode2 ? CdSectorMode.Mode2Form1 : CdSectorMode.Mode1, target, null, default, retainedLoggedFraming);
            Assert.Equal(!wrongHash, matched); Assert.Equal(wrongHash ? source : expected, File.ReadAllBytes(path));
            Assert.Single(Directory.GetFiles(root));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task NativeSourceRouteComposesLoggedFramingWithPayloadDerivedRunout(bool wrongSha1)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var source = Build(true, false, true); var expected = Build(true, true, true);
            string path = Path.Combine(root, "source.bin"); File.WriteAllBytes(path, source);
            var i = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 22, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, ExpectedImageCrc32: Crc32.Compute(expected).ToString("x8"),
                ExpectedImageMd5: Convert.ToHexString(MD5.HashData(expected)),
                ExpectedImageSha1: wrongSha1 ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(expected)))
            { DicBlockIndicatorLbas = new HashSet<long> { 20, 21 } };
            var result = await DicNativeSourceRepairService.TryRecoverAsync(i, path, root, null, default);
            Assert.Equal(source, File.ReadAllBytes(path));
            if (wrongSha1) Assert.Null(result);
            else { Assert.NotNull(result); Assert.Equal(expected, File.ReadAllBytes(result.FilePath)); }
        }
        finally { Directory.Delete(root, true); }
    }
    private static byte[] Build(bool mode2, bool wanted, bool fade)
    {
        var image = new byte[22 * 2352]; var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
        int u = mode2 ? 24 : 16, word = 0x13572468;
        for (int lba = 0; lba < 22; lba++)
        {
            var payload = new byte[2048];
            if (lba < 20) new Random(lba).NextBytes(payload);
            if (lba == 16) { payload[0] = 1; "CD001"u8.CopyTo(payload.AsSpan(1)); BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(80), mode2 ? 20u : 22u); }
            if (lba == 21)
            {
                new Random(135).NextBytes(payload);
                var wordBytes = BitConverter.GetBytes(word);
                for (int p = 1920; p < 2048; p++) payload[p] = (byte)(wordBytes[p % 4] ^ mask[u + p]);
            }
            var frame = image.AsSpan(lba * 2352, 2352);
            if (mode2) SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 0, 0, frame);
            else SkeletonResurrectionService.BuildMode1Sector(lba, payload, frame);
        }
        if (!wanted) return image;
        var first = image.AsSpan(20 * 2352, 2352); var last = image.AsSpan(21 * 2352, 2352);
        first[15] |= 0xe0; last[15] |= 0xc0;
        if (mode2) first[16..].Clear();
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(first[2064..], CdRawSectorCodec.ComputeEdc(first[..2064]));
            CdRawSectorCodec.GenerateEcc(first, false);
        }
        for (int p = u + 2048; p < 2352; p++) last[p] = (byte)(BitConverter.GetBytes(word)[p % 4] ^ mask[p]);
        if (fade)
        {
            // Independent signed linear interpolation to the observed -256 endpoint.
            for (int i = 0; i < 3; i++)
            {
                long numerator = (long)word * (3 - i) - 256L * (i + 1);
                int value = (int)Math.Floor(numerator / 4.0);
                var bytes = BitConverter.GetBytes(value);
                for (int j = 0; j < 4; j++) last[2340 + i * 4 + j] = (byte)(bytes[j] ^ mask[2340 + i * 4 + j]);
            }
        }
        return image;
    }
}
