using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public class JolietVolumeSequenceTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    public void LoggedSupplementaryRootPreservesItsVolumeNumber(ushort number)
    {
        byte[] descriptor = Descriptor(number);
        Assert.Equal(number, DicLogImportService.ReadJolietVolumeSequenceNumber(descriptor));
        descriptor[186] ^= 1;
        Assert.Equal((ushort)1, DicLogImportService.ReadJolietVolumeSequenceNumber(descriptor));
    }

    [Fact]
    public void AbsentOrInvalidRootCannotProveVolumeZero()
    {
        Assert.Equal((ushort)1, DicLogImportService.ReadJolietVolumeSequenceNumber([]));
        var descriptor = Descriptor(0);
        descriptor[181] = 0;
        Assert.Equal((ushort)1, DicLogImportService.ReadJolietVolumeSequenceNumber(descriptor));
    }

    private static byte[] Descriptor(ushort number)
    {
        var bytes = new byte[2048];
        bytes[0] = 2; "CD001"u8.CopyTo(bytes.AsSpan(1));
        bytes[156] = 34; bytes[181] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(184), number);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(186), number);
        return bytes;
    }
}
