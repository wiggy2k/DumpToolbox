using System.Buffers.Binary;
namespace DumpToolbox.Core.Tests;

public sealed class EnhancedCdSourceExtractionTests
{
    [Theory]
    [InlineData(12300, true, false)]
    [InlineData(12300, false, false)]
    [InlineData(0, false, false)]
    [InlineData(12300, true, true)]
    public async Task UsesProvenRawTrackOriginWithoutGuessingRelativeExtents(int origin, bool absolute, bool inconsistentHeader)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int extentOrigin = absolute ? origin : 0;
            var cooked = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            var pvd = cooked[16]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Both(pvd.AsSpan(80), 64); pvd[129] = 8; pvd[130] = 8;
            Record(pvd.AsSpan(156), extentOrigin + 20, 2048, true, [0]);
            cooked[17][0] = 255; "CD001"u8.CopyTo(cooked[17].AsSpan(1)); cooked[17][6] = 1;
            int at = Record(cooked[20], extentOrigin + 20, 2048, true, [0]);
            at += Record(cooked[20].AsSpan(at), extentOrigin + 20, 2048, true, [1]);
            Record(cooked[20].AsSpan(at), extentOrigin + 30, 4, false, "TEST.BIN;1"u8.ToArray());
            new byte[] { 9, 8, 7, 6 }.CopyTo(cooked[30], 0);
            var raw = new byte[64 * 2352]; for (int l = 0; l < 64; l++) SkeletonResurrectionService.BuildMode1Sector(origin + l, cooked[l], raw.AsSpan(l * 2352, 2352));
            if (inconsistentHeader) raw[16 * 2352 + 14] ^= 1;
            string source = Path.Combine(root, "track.bin"), files = Path.Combine(root, "files"); File.WriteAllBytes(source, raw);
            if (inconsistentHeader)
            {
                await Assert.ThrowsAsync<EndOfStreamException>(() => new DicDonorImageService().ExtractAllAsync(source, files));
                return;
            }
            var extraction = await new DicDonorImageService().ExtractAllAsync(source, files);
            Assert.Equal(1, extraction.FilesExtracted);
            Assert.Equal(new byte[] { 9, 8, 7, 6 }, File.ReadAllBytes(Path.Combine(files, "TEST.BIN")));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> bytes, int n) { BinaryPrimitives.WriteInt32LittleEndian(bytes, n); BinaryPrimitives.WriteInt32BigEndian(bytes[4..], n); }
    private static int Record(Span<byte> bytes, int extent, int length, bool directory, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); bytes[..size].Clear(); bytes[0] = (byte)size;
        Both(bytes[2..], extent); Both(bytes[10..], length); bytes[18] = 120; bytes[19] = 1; bytes[20] = 1;
        bytes[25] = directory ? (byte)2 : (byte)0; bytes[28] = 1; bytes[31] = 1; bytes[32] = (byte)name.Length; name.CopyTo(bytes[33..]); return size;
    }
}
