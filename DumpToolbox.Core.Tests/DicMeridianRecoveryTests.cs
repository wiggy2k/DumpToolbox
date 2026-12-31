using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicMeridianRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MeridianHeaderAndBufferedTailRequireStrongHash(bool wrongMd5)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = new byte[1000 * 2352]; var zero = new byte[2048];
            for (int lba = 0; lba < 1000; lba++) Frame(image, lba, zero);
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1; Both(pvd, 80, 1200);
            Encoding.ASCII.GetBytes("MERIDIAN_DATA_CD_PUBLISHER").CopyTo(pvd, 446); Frame(image, 16, pvd);
            var random = new Random(912); for (int lba = 804; lba < 824; lba++) { var payload = new byte[2048]; random.NextBytes(payload); Frame(image, lba, payload); }
            var expected = (byte[])image.Clone(); var md = new byte[2048]; "MD20"u8.CopyTo(md);
            Both(md, 4, 1192); Both(md, 12, 152); Both(md, 20, 16384); Both(md, 28, 16384); BinaryPrimitives.WriteUInt32LittleEndian(md.AsSpan(36), 1); Frame(expected, 15, md);
            Frame(expected, 848, image.AsSpan(820 * 2352 + 16, 2048).ToArray()); Frame(expected, 849, image.AsSpan(821 * 2352 + 16, 2048).ToArray());
            string path = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"); File.WriteAllBytes(path, image); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 1000,
                [new("/LAST.DAT", 804, 19 * 2048 + 512, null, null)], "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
            var result = await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(inspection, path);
            Assert.Equal(!wrongMd5, result is not null); Assert.Equal(wrongMd5 ? image : expected, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Frame(byte[] image, int lba, byte[] user) => SkeletonResurrectionService.BuildMode1Sector(lba, user, image.AsSpan(lba * 2352, 2352));
    private static void Both(byte[] bytes, int offset, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value); BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset + 4), value); }
}
