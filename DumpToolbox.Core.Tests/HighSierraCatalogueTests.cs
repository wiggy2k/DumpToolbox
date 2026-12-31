using System.Buffers.Binary;
using System.Security.Cryptography;
using DumpToolbox.Core;

namespace DumpToolbox.Core.Tests;

public sealed class HighSierraCatalogueTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CataloguesHighSierraDirectoriesAndLogicalFileBytes(bool raw)
    {
        byte[] image = new byte[24 * 2048];
        byte[] payload = "High Sierra payload"u8.ToArray();
        image[16 * 2048 + 8] = 1;
        "CDROM"u8.CopyTo(image.AsSpan(16 * 2048 + 9));
        image[16 * 2048 + 14] = 1;
        "TEST"u8.CopyTo(image.AsSpan(16 * 2048 + 48));
        Record(image.AsSpan(16 * 2048 + 180), 20, 2048, 2, [0]);
        Record(image.AsSpan(20 * 2048), 21, 2048, 2, "DIR"u8.ToArray());
        Record(image.AsSpan(21 * 2048), 22, (uint)payload.Length, 0, "FILE.TXT;1"u8.ToArray());
        payload.CopyTo(image.AsSpan(22 * 2048));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        try
        {
            if (raw)
            {
                byte[] sectors = new byte[24 * 2352];
                for (int i = 0; i < 24; i++)
                    SkeletonResurrectionService.BuildMode1Sector(i, image.AsSpan(i * 2048, 2048), sectors.AsSpan(i * 2352, 2352));
                image = sectors;
            }
            await File.WriteAllBytesAsync(path, image);
            var content = await new SkeletonResurrectionService().ScanImageContentsForCatalogueAsync(path);
            var file = Assert.Single(content.Files);
            Assert.Equal("HighSierra", content.ScannerKind);
            Assert.Equal("/DIR/FILE.TXT", file.RelativePath);
            Assert.Equal(Convert.ToHexString(SHA1.HashData(payload)).ToLowerInvariant(), file.Sha1);
            Assert.Equal(22L, file.ImageLba);
        }
        finally { File.Delete(path); }
    }

    private static void Record(Span<byte> target, uint lba, uint length, byte flags, byte[] name)
    {
        target[0] = (byte)(33 + name.Length + (name.Length % 2 == 0 ? 1 : 0));
        BinaryPrimitives.WriteUInt32LittleEndian(target[2..], lba);
        BinaryPrimitives.WriteUInt32BigEndian(target[6..], lba);
        BinaryPrimitives.WriteUInt32LittleEndian(target[10..], length);
        BinaryPrimitives.WriteUInt32BigEndian(target[14..], length);
        target[24] = flags;
        target[32] = (byte)name.Length;
        name.CopyTo(target[33..]);
    }
}
