using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicDonorIdentityTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task BlankLabelsPermitExactDescriptorDonorsButRetainIdentityChecks(
        bool differentDescriptor, bool conflictingLogLabel, bool expectedSameDisc)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string target = Path.Combine(root, "target.iso"), donor = Path.Combine(root, "donor.iso");
            byte[] image = Image(); File.WriteAllBytes(target, image);
            if (differentDescriptor) image[16 * 2048 + 574] = (byte)'X';
            File.WriteAllBytes(donor, image);
            var inspection = new SkeletonInspectionResult(target, "", SkeletonImageKind.Cooked2048,
                2048, 0, 24, [], conflictingLogLabel ? "OTHER" : "", 0, 0, SkeletonSourceKind.DiscImageCreator);
            var result = await new DicDonorImageService().MatchAsync(inspection, donor, Path.Combine(root, "cache"), true);
            Assert.Equal(expectedSameDisc, result.SameDisc);
            Assert.Equal(!differentDescriptor, result.PvdMatches);
            Assert.Equal(!conflictingLogLabel, result.VolumeIdentifierMatches);
            if (!expectedSameDisc) Assert.Equal(0, result.MetadataSectorsApplied);
            else Assert.True(result.MetadataSectorsApplied > 0);
        }
        finally { Directory.Delete(root, true); }
    }

    private static byte[] Image()
    {
        var image = new byte[24 * 2048];
        var pvd = image.AsSpan(16 * 2048, 2048);
        pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
        pvd.Slice(40, 32).Fill((byte)' ');
        Both(pvd[80..], 24); BinaryPrimitives.WriteUInt16LittleEndian(pvd[128..], 2048);
        BinaryPrimitives.WriteUInt16BigEndian(pvd[130..], 2048);
        Record(pvd[156..], 0);
        var end = image.AsSpan(17 * 2048, 2048); end[0] = 255; "CD001"u8.CopyTo(end[1..]); end[6] = 1;
        Record(image.AsSpan(20 * 2048), 0); Record(image.AsSpan(20 * 2048 + 34), 1);
        return image;
    }
    private static void Both(Span<byte> bytes, uint value)
    { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    private static void Record(Span<byte> bytes, byte id)
    {
        bytes[0] = 34; Both(bytes[2..], 20); Both(bytes[10..], 2048); bytes[25] = 2;
        bytes[28] = 1; bytes[31] = 1; bytes[32] = 1; bytes[33] = id;
    }
}
