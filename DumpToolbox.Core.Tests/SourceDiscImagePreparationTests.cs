using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace DumpToolbox.Core.Tests;

public class SourceDiscImagePreparationTests
{
    [Theory]
    [InlineData(2048)]
    [InlineData(2352)]
    [InlineData(2448)]
    public async Task CdiDataTrackExcludesPregapAndFooterAndPreservesMainChannel(int size)
    {
        string root = Path.Combine(Path.GetTempPath(), "source-container-test-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            byte[] main = Enumerable.Range(0, 24 * (size == 2048 ? 2048 : 2352)).Select(i => (byte)(i * 17)).ToArray();
            using var image = new MemoryStream();
            image.Write(new byte[150 * size]);
            for (int i = 0; i < 24; i++)
            {
                image.Write(main.AsSpan(i * (size == 2048 ? 2048 : 2352), size == 2048 ? 2048 : 2352));
                if (size == 2448) image.Write(Enumerable.Repeat((byte)0xA5, 96).ToArray());
            }
            uint descriptorOffset = (uint)image.Length;
            using (var w = new BinaryWriter(image, Encoding.ASCII, true))
            {
                w.Write((ushort)1); w.Write((ushort)1); w.Write(0u);
                byte[] mark = [0, 0, 1, 0, 0, 0, 255, 255, 255, 255];
                w.Write(mark); w.Write(mark); w.Write(new byte[4]); w.Write((byte)0);
                w.Write(new byte[31]); w.Write((ushort)2); w.Write(150u); w.Write(24u);
                w.Write(0u); w.Write(new byte[2]); w.Write((byte)1); w.Write(new byte[7]);
                w.Write(0u); w.Write(0u); w.Write(0u); w.Write(24); w.Write(new byte[16]);
                w.Write(size == 2048 ? 0u : size == 2352 ? 2u : 3u);
                w.Write(new byte[5]); w.Write(174);
                w.Write(new byte[107]); w.Write(0u); w.Write(new byte[2]); w.Write((byte)0); w.Write(new byte[5]);
                w.Write(0x80000004u); w.Write(descriptorOffset);
            }
            string source = Path.Combine(root, "disc.cdi");
            byte[] original = image.ToArray();
            await File.WriteAllBytesAsync(source, original);
            var prepared = await SourceDiscImagePreparation.PrepareAsync(source);
            Assert.Equal(main, await File.ReadAllBytesAsync(prepared.Path));
            Assert.Equal(size != 2048, prepared.ExactRawSectors);
            Assert.Equal(prepared.Path, (await SourceDiscImagePreparation.PrepareAsync(source)).Path);
            Assert.Equal(original, await File.ReadAllBytesAsync(source));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(2352)]
    [InlineData(2448)]
    public async Task MdsAndMdfSelectSameNativeMainChannel(int size)
    {
        string root = Path.Combine(Path.GetTempPath(), "source-container-test-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            byte[] descriptor = new byte[200];
            "MEDIA DESCRIPTOR"u8.CopyTo(descriptor);
            descriptor[16] = 1; descriptor[17] = 5;
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(20), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(80), 88);
            BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(92), 24);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(96), 1);
            descriptor[98] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(100), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(102), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(108), 112);
            descriptor[112] = 0xAA; descriptor[113] = (byte)(size == 2448 ? 8 : 0);
            descriptor[114] = 0x14; descriptor[116] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(124), 192);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(128), (ushort)size);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(160), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(196), 24);
            string mds = Path.Combine(root, "disc.mds"), mdf = Path.ChangeExtension(mds, ".mdf");
            await File.WriteAllBytesAsync(mds, descriptor);
            byte[] main = Enumerable.Range(0, 24 * 2352).Select(i => (byte)(i * 19)).ToArray();
            using var image = new MemoryStream();
            for (int i = 0; i < 24; i++)
            {
                image.Write(main.AsSpan(i * 2352, 2352));
                if (size == 2448) image.Write(new byte[96]);
            }
            await File.WriteAllBytesAsync(mdf, image.ToArray());
            var prepared = await SourceDiscImagePreparation.PrepareAsync(mds);
            Assert.True(prepared.ExactRawSectors);
            Assert.Equal(main, await File.ReadAllBytesAsync(prepared.Path));
            Assert.Equal(prepared.Path, (await SourceDiscImagePreparation.PrepareAsync(mdf)).Path);
            Assert.Equal(image.ToArray(), await File.ReadAllBytesAsync(mdf));
        }
        finally { Directory.Delete(root, true); }
    }
}
