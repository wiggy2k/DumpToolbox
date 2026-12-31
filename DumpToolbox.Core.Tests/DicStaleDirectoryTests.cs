using System.Buffers.Binary;
using System.Text;
namespace DumpToolbox.Core.Tests;
public sealed class DicStaleDirectoryTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task CompactSnapshotNeedsGeometryFreeSpaceAndEveryHash(bool wrongMd5, bool occupied, bool gear)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            byte[] rootDate = [120, 1, 1, 12, 0, 0, 0], currentDate = [120, 1, 3, 10, 0, 0, 0], oldDate = [120, 1, 1, 12, 0, 32, 0];
            var image = new byte[100 * 2048]; Descriptor(image, 16, 1, 24, gear); Descriptor(image, 17, 2, 19, gear);
            image[18 * 2048] = 255; "CD001"u8.CopyTo(image.AsSpan(18 * 2048 + 1));
            Body(false, 24, 24, rootDate, rootDate, [(60, 4, false, "ALPHA.TXT"), (30, 2048, true, "PARENT"), (61, 4, false, "_NOTE.TXT")]).CopyTo(image, 24 * 2048);
            Body(true, 19, 19, rootDate, rootDate, [(60, 4, false, "Alpha.txt"), (29, 2048, true, "Parent"), (61, 4, false, "_note.txt")]).CopyTo(image, 19 * 2048);
            Body(false, 30, 24, currentDate, rootDate, [(32, 2048, true, "CHILD")]).CopyTo(image, 30 * 2048);
            Body(true, 29, 19, currentDate, rootDate, [(31, 2048, true, "Child")]).CopyTo(image, 29 * 2048);
            Body(false, 32, 30, currentDate, currentDate, [(43, 4, false, "PAYLOAD.DAT")]).CopyTo(image, 32 * 2048);
            Body(true, 31, 29, currentDate, currentDate, [(43, 4, false, "Payload.dat")]).CopyTo(image, 31 * 2048);
            image[43 * 2048] = 7; image[60 * 2048] = 8; image[61 * 2048] = 9;
            if (occupied) image[25 * 2048] = 127;
            var target = (byte[])image.Clone();
            Body(false, 26, 24, oldDate, rootDate, [(28, 2048, true, "CHILD")]).CopyTo(target, 26 * 2048);
            Body(true, 25, 19, oldDate, rootDate, [(27, 2048, true, "Child")]).CopyTo(target, 25 * 2048);
            Body(false, 28, 26, oldDate, oldDate, [(39, 4, false, "PAYLOAD.DAT")]).CopyTo(target, 28 * 2048);
            Body(true, 27, 25, oldDate, oldDate, [(39, 4, false, "Payload.dat")]).CopyTo(target, 27 * 2048);
            Body(true, 19, 19, rootDate, rootDate, [(61, 4, false, "_note.txt"), (60, 4, false, "Alpha.txt"), (29, 2048, true, "Parent")]).CopyTo(target, 19 * 2048);
            string baseline = Path.Combine(root, "baseline.iso"), expected = Path.Combine(root, "target.iso");
            File.WriteAllBytes(baseline, image); File.WriteAllBytes(expected, target);
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = new SkeletonInspectionResult(baseline, "", SkeletonImageKind.Cooked2048, 2048, 0, 100,
                [new("/PARENT/CHILD/PAYLOAD.DAT", 43, 4, null, null), new("/ALPHA.TXT", 60, 4, null, null), new("/_NOTE.TXT", 61, 4, null, null)],
                "", 0, 0, SkeletonSourceKind.DiscImageCreator, hashes.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
            var result = await new DicStaleDirectoryRecoveryService().TryRecoverAsync(inspection, baseline);
            bool pass = gear && !wrongMd5 && !occupied;
            Assert.Equal(pass, result is not null); Assert.Equal(pass ? target : image, File.ReadAllBytes(baseline));
            Assert.Empty(Directory.GetFiles(root, "*.stale-directory-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static byte[] Body(bool unicode, uint self, uint parent, byte[] date, byte[] parentDate, (uint Extent, uint Length, bool Directory, string Name)[] children)
    {
        var data = new byte[2048]; int at = Record(data, 0, self, 2048, true, [0], date);
        at += Record(data, at, parent, 2048, true, [1], parentDate);
        foreach (var child in children) at += Record(data, at, child.Extent, child.Length, child.Directory,
            unicode ? Encoding.BigEndianUnicode.GetBytes(child.Name) : Encoding.ASCII.GetBytes(child.Name), [120, 1, 1, 8, 0, 0, 0]);
        return data;
    }
    private static int Record(byte[] data, int at, uint extent, uint length, bool directory, byte[] name, byte[] date)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); data[at] = (byte)size;
        Both(data.AsSpan(at + 2), extent); Both(data.AsSpan(at + 10), length); date.CopyTo(data, at + 18);
        data[at + 25] = directory ? (byte)2 : (byte)0; data[at + 28] = data[at + 31] = 1; data[at + 32] = (byte)name.Length; name.CopyTo(data, at + 33);
        return size;
    }
    private static void Descriptor(byte[] data, int lba, byte type, uint root, bool gear)
    {
        int at = lba * 2048; data[at] = type; "CD001"u8.CopyTo(data.AsSpan(at + 1)); data[at + 6] = 1;
        if (gear) "GEAR CD DVD RECORDING"u8.CopyTo(data.AsSpan(at + 8));
        if (type == 2) "%/@"u8.CopyTo(data.AsSpan(at + 88)); Both(data.AsSpan(at + 80), 100);
        Record(data, at + 156, root, 2048, true, [0], [120, 1, 1, 12, 0, 0, 0]);
    }
    private static void Both(Span<byte> bytes, uint value)
    { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
}
