using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinMode1BlankRawTailTests
{
    [Theory]
    [InlineData(150, false, false, false)]
    [InlineData(300, false, false, false)]
    [InlineData(150, true, false, false)]
    [InlineData(150, false, true, false)]
    [InlineData(150, false, false, true)]
    public async Task SilentTerminalRunRequiresEveryHashAndZeroPayloadOutsideVolume(int count, bool wrongMd5, bool livePayload, bool withinVolume)
    {
        string root = Path.Combine(Path.GetTempPath(), "blank-mode1-tail-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int sectors = 600, volume = 80;
            byte[] cooked = new byte[sectors * 2048];
            new Random(913).NextBytes(cooked.AsSpan(0, volume * 2048));
            cooked[16 * 2048] = 1; "CD001"u8.CopyTo(cooked.AsSpan(16 * 2048 + 1));
            int declared = withinVolume ? sectors : volume;
            BinaryPrimitives.WriteUInt32LittleEndian(cooked.AsSpan(16 * 2048 + 80), (uint)declared);
            BinaryPrimitives.WriteUInt32BigEndian(cooked.AsSpan(16 * 2048 + 84), (uint)declared);
            if (livePayload) cooked[(sectors - count) * 2048 + 100] = 75;
            byte[] baseline = new byte[sectors * 2352];
            for (int lba = 0; lba < sectors; lba++) SkeletonResurrectionService.BuildMode1Sector(lba, cooked.AsSpan(lba * 2048, 2048), baseline.AsSpan(lba * 2352, 2352));
            byte[] expected = (byte[])baseline.Clone(); expected.AsSpan((sectors - count) * 2352, count * 2352).Clear();
            var target = new HashTarget(expected.Length, Crc32.Compute(expected), wrongMd5 ? new string('0', 32) : Convert.ToHexString(MD5.HashData(expected)), Sha1: Convert.ToHexString(SHA1.HashData(expected)));
            string input = Path.Combine(root, "input.iso"), output = Path.Combine(root, "output.bin"); File.WriteAllBytes(input, cooked);
            await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode1, target: target);
            Assert.Equal(wrongMd5 || livePayload || withinVolume ? baseline : expected, File.ReadAllBytes(output));
            Assert.Equal(cooked, File.ReadAllBytes(input)); Assert.Empty(Directory.GetFiles(root, "*.partial*"));
        }
        finally { Directory.Delete(root, true); }
    }
}
