using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicRunoutIslandRecoveryTests
{
    [Fact]
    public void ResumptionModelMatchesIndependentCompleteSectorVector()
    {
        var basis = new byte[2352];
        SkeletonResurrectionService.BuildMode2Form1Sector(20026, new byte[2048], 0, 0, 0, 0, basis);
        var result = CdRunoutIslandModel.WithIsland(DicScrambledRunoutRecoveryService.BuildTerminal(basis, 608, 1, false), 1640, 0xE9);
        result[15] = 0xC2;
        Assert.Equal("987254673C6F6D1A8EFD53A004199608C92DB74B", Convert.ToHexString(SHA1.HashData(result)));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task JointSearchRequiresAllHashesAndProtectsCapturedAndLiveSectors(bool wrongSha1, bool captured, bool live)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var cooked = new byte[40 * 2048];
            cooked[17 * 2048] = 2; "CD001"u8.CopyTo(cooked.AsSpan(17 * 2048 + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(cooked.AsSpan(17 * 2048 + 158), 20);
            for (int record = 0; record < 2; record++)
            {
                int p = 20 * 2048 + record * 48; cooked[p] = 48; cooked[p + 25] = 2;
                cooked[p + 32] = 1; cooked[p + 33] = (byte)record; cooked[p + 40] = (byte)'X'; cooked[p + 41] = (byte)'A'; cooked[p + 42] = 0xFE;
            }
            var baseline = new byte[40 * 2352];
            for (int lba = 0; lba < 40; lba++) SkeletonResurrectionService.BuildMode2Form1Sector(lba, cooked.AsSpan(lba * 2048, 2048), 0, 0, 0, 0, baseline.AsSpan(lba * 2352, 2352));
            var target = (byte[])baseline.Clone(); target[38 * 2352 + 15] = 0xE2;
            var terminal = CdRunoutIslandModel.WithIsland(DicScrambledRunoutRecoveryService.BuildTerminal(baseline.AsSpan(39 * 2352, 2352).ToArray(), 608, 1, false), 1640, 0xE9);
            terminal[15] = 0xC2; terminal.CopyTo(target, 39 * 2352);
            target[20 * 2352 + 66] = target[20 * 2352 + 114] = 0;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(20 * 2352, 2352));
            string image = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(image, baseline);
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 40,
                live ? [new("/live.dat", 39, 1, null, null)] : [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                DicBlockIndicatorLbas = new HashSet<long> { 38, 39 },
                DicExactRawSectorOverrides = captured ? new Dictionary<long, byte[]> { { 39, terminal } } : null,
                ExpectedImageCrc32 = Crc32.Compute(target).ToString("x8"), ExpectedImageMd5 = Convert.ToHexString(MD5.HashData(target)),
                ExpectedImageSha1 = wrongSha1 ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(target))
            };
            var recovered = await new DicRunoutIslandRecoveryService().TryRecoverAsync(inspection, image);
            bool pass = !(wrongSha1 || captured || live);
            Assert.Equal(pass, recovered is not null);
            Assert.Equal(pass ? target : baseline, File.ReadAllBytes(image));
            Assert.Empty(Directory.GetFiles(root, "*.runout-island-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
}
