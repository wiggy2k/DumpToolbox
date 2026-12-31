using System.Buffers.Binary;
using System.Text;
namespace DumpToolbox.Core.Tests;
public sealed class DicPeriodicFillTests
{
    [Theory]
    [InlineData(true, false, 3)]
    [InlineData(false, false, 3)]
    [InlineData(true, true, 3)]
    [InlineData(true, false, 2)]
    public async Task FillRequiresAnchorsAndStrongHashAndProtectsPayloads(bool tails, bool wrongHash, int anchors)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); try
        {
            var image = new byte[36 * 2048]; void Both(int p, uint v) { BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(p), v); BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(p + 4), v); }
            image[16 * 2048] = 1; "CD001"u8.CopyTo(image.AsSpan(16 * 2048 + 1)); Both(16 * 2048 + 80, 32); image[17 * 2048] = 255; "CD001"u8.CopyTo(image.AsSpan(17 * 2048 + 1)); void Dot(int p, byte id) { image[p] = 34; Both(p + 2, 20); Both(p + 10, 2048); image[p + 18] = 100; image[p + 19] = 1; image[p + 20] = 1; image[p + 25] = 2; image[p + 28] = image[p + 31] = 1; image[p + 32] = 1; image[p + 33] = id; }
            Dot(16 * 2048 + 156, 0); Dot(20 * 2048, 0); Dot(20 * 2048 + 34, 1);
            void Fill(byte[] b, int lba, int start) { for (int p = start; p < 2048; p++) b[lba * 2048 + p] = (byte)(p % 2 == 0 ? 0x12 : 0x34); }
            for (int n = 0; n < anchors; n++) Fill(image, 24 + n, 0); image[23 * 2048] = 7; image[31 * 2048] = 9; var target = (byte[])image.Clone(); for (int n = 0; n < 32; n++) { if (n is 16 or 17 or 20 or 30) continue; if (n is 23 or 31) { if (tails) Fill(target, n, n == 23 ? 7 : 3); } else Fill(target, n, 0); }
            string baseline = Path.Combine(root, "baseline.iso"), expected = Path.Combine(root, "target.iso"), log = Path.Combine(root, "disc_mainInfo.txt"); File.WriteAllBytes(baseline, image); File.WriteAllBytes(expected, target); var text = new StringBuilder("========== Check Volume Descriptor ==========\n"); for (int lba = 24; lba < 24 + anchors; lba++) { text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:X5}]: Main Channel =========="); var raw = new byte[2352]; Array.Fill(raw, (byte)255, 1, 10); raw[13] = 2; raw[14] = (byte)((lba / 10 << 4) | (lba % 10)); raw[15] = 1; image.AsSpan(lba * 2048, 2048).CopyTo(raw.AsSpan(16)); for (int p = 0; p < 2352; p += 16) text.AppendLine($"{p:X4} : " + string.Join(" ", raw.AsSpan(p, Math.Min(16, 2352 - p)).ToArray().Select(b => b.ToString("X2")))); }
            File.WriteAllText(log, text.ToString()); var h = await new HashCalculationService().CalculateAsync(expected, new()); var i = new SkeletonInspectionResult(baseline, "", SkeletonImageKind.Cooked2048, 2048, 0, 36, [new("/one", 23, 7, null, null), new("/full", 30, 2048, null, null), new("/two", 31, 3, null, null)], "", 0, 0, SkeletonSourceKind.DiscImageCreator, h.Hashes["CRC32"], wrongHash ? new string('0', 32) : h.Hashes["MD5"], h.Hashes["SHA-1"]) { CompanionPaths = [log] }; Assert.Equal(anchors, DicRawErrorRecoveryService.ReadCaptures(log).Count); var result = await new DicPeriodicFillRecoveryService().TryRecoverAsync(i, baseline); bool pass = !wrongHash && anchors >= 3; Assert.Equal(pass, result is not null); Assert.Equal(pass ? target : image, File.ReadAllBytes(baseline)); Assert.Empty(Directory.GetFiles(root, "*.periodic-fill-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
}




