using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicIdentifierPaddingRecoveryTests
{
    [Theory]
    [InlineData("match")]
    [InlineData("partial")]
    [InlineData("md5")]
    [InlineData("sha1")]
    [InlineData("capture")]
    [InlineData("body")]
    public async Task ImapiShiftedSpecialRecordsGeneratePaddingFromMetadataAndRequireEveryHash(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var source = new byte[40 * 2352]; for (int n = 0; n < 40; n++) Frame(source, n, new byte[2048]);
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Encoding.ASCII.GetBytes("Windows IMAPI ISO-9660 Formatter").CopyTo(pvd, 446); Frame(source, 16, pvd);
            var svd = new byte[2048]; svd[0] = 2; "CD001"u8.CopyTo(svd.AsSpan(1)); "%/E"u8.CopyTo(svd.AsSpan(88)); Record(svd, 156, 22, [0], true); Frame(source, 17, svd);
            var parent = new byte[2048]; int p = Record(parent, 0, 22, [0], true); p += Record(parent, p, 22, [1], true);
            int first = p + 43; p += Record(parent, p, 23, Encoding.BigEndianUnicode.GetBytes("Alpha"), true);
            p += Record(parent, p, 24, Encoding.BigEndianUnicode.GetBytes("LongerDirectory"), true);
            int later = p + 43; Record(parent, p, 25, Encoding.BigEndianUnicode.GetBytes("Gamma"), true); Frame(source, 22, parent);
            var nested = new byte[2048]; p = Record(nested, 0, 23, [0], true); int parentRecord = p; p += Record(nested, p, 22, [1], true);
            nested[parentRecord + 23] = 42; // Use a distinct value to check that the field is read directly.
            int shortName = p + 35; p += Record(nested, p, 26, Encoding.BigEndianUnicode.GetBytes("P"), true);
            int sixLetters = p + 45; Record(nested, p, 27, Encoding.BigEndianUnicode.GetBytes("Readme"), true); Frame(source, 23, nested);
            foreach (int lba in new[] { 24, 25, 26, 27 })
            { var leaf = new byte[2048]; int at = Record(leaf, 0, (uint)lba, [0], true); Record(leaf, at, lba < 26 ? 22u : 23u, [1], true); Frame(source, lba, leaf); }
            var expected = (byte[])source.Clone(); parent[first] = 1; nested[shortName] = 42; nested[sixLetters] = 1;
            Frame(expected, 22, parent); Frame(expected, 23, nested);
            if (scenario == "partial") { parent[first] = 1; Frame(source, 22, parent); }
            if (scenario == "body") { var body = new byte[2048]; body[8] = 1; Frame(source, 30, body); }
            string path = Path.Combine(root, "source.bin"), target = Path.Combine(root, "target.bin"); File.WriteAllBytes(path, source); File.WriteAllBytes(target, expected);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 40,
                [new("/file", 30, 16, null, null)], "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                h.Hashes["CRC32"], scenario == "md5" ? new string('0', 32) : h.Hashes["MD5"], scenario == "sha1" ? new string('0', 40) : h.Hashes["SHA-1"])
                { DicExactMainInfoLbas = scenario == "capture" ? new HashSet<long> { 23 } : null };
            var actual = await new DicJolietIdentifierPaddingRecoveryService().TryRecoverAsync(inspection, path);
            bool accepted = scenario is "match" or "partial"; Assert.Equal(accepted, actual is not null);
            Assert.Equal(accepted ? expected : source, File.ReadAllBytes(path));
            Assert.Equal((byte)0, File.ReadAllBytes(path)[22 * 2352 + 16 + later]);
            Assert.Empty(Directory.GetFiles(root, "*.imapi-scratch-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, true, false)]
    [InlineData(false, false, false, false, true)]
    public async Task ImapiDirectoryPaddingRequiresEveryHashAndPreservesFiles(
        bool wrongMd5, bool wrongSha1, bool otherFormatter, bool logged, bool wrongSize)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = new byte[40 * 2352]; for (int n = 0; n < 40; n++) Frame(image, n, new byte[2048]);
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Encoding.ASCII.GetBytes(otherFormatter ? "OTHER" : "Windows IMAPI ISO-9660 Formatter").CopyTo(pvd, 446); Frame(image, 16, pvd);
            var svd = new byte[2048]; svd[0] = 2; "CD001"u8.CopyTo(svd.AsSpan(1)); "%/E"u8.CopyTo(svd.AsSpan(88)); Record(svd, 156, 22, [0], true); Frame(image, 17, svd);
            var directory = new byte[2048]; int pos = Record(directory, 0, 22, [0], true); pos += Record(directory, pos, 22, [1], true);
            var positions = new List<int>();
            foreach (var (name, lba) in new[] { ("Short", 23u), ("Other", 24u), ("Redist", 25u) })
            {
                byte[] id = Encoding.BigEndianUnicode.GetBytes(name); positions.Add(pos + 33 + id.Length); pos += Record(directory, pos, lba, id, true);
            }
            Record(directory, pos, 28, Encoding.BigEndianUnicode.GetBytes("abcde"), false);
            Frame(image, 22, directory);
            var nested = new byte[2048]; int nestedPos = Record(nested, 0, 23, [0], true); nestedPos += Record(nested, nestedPos, 22, [1], true);
            Record(nested, nestedPos, 26, Encoding.BigEndianUnicode.GetBytes("Server"), true); Frame(image, 23, nested);
            var expected = (byte[])image.Clone(); foreach (int slot in positions) directory[slot] = 1; Frame(expected, 22, directory);
            string path = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"); File.WriteAllBytes(path, image); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, wrongSize ? 41 : 40,
                [new("/abcde", 28, 16, null, null)], "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], wrongSha1 ? new string('0', 40) : hashes.Hashes["SHA-1"])
                { DicExactMainInfoLbas = logged ? new HashSet<long> { 22 } : null };
            var result = await new DicJolietIdentifierPaddingRecoveryService().TryRecoverAsync(inspection, path);
            bool accepted = !wrongMd5 && !wrongSha1 && !otherFormatter && !logged && !wrongSize;
            Assert.Equal(accepted, result is not null); Assert.Equal(accepted ? expected : image, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, true)]
    public async Task SharedPaddingRequiresFormatterAndEveryHash(bool wrongMd5, bool otherFormatter, bool logged, bool twoClasses = false)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = new byte[40 * 2352]; for (int n = 0; n < 40; n++) Frame(image, n, new byte[2048]);
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Encoding.ASCII.GetBytes(otherFormatter ? "OTHER" : "CEQUADRAT WINONCD").CopyTo(pvd, 446); Frame(image, 16, pvd);
            var svd = new byte[2048]; svd[0] = 2; "CD001"u8.CopyTo(svd.AsSpan(1)); "%/E"u8.CopyTo(svd.AsSpan(88)); Record(svd, 156, 22, [0], true); Frame(image, 17, svd);
            var directory = new byte[2048]; int p = Record(directory, 0, 22, [0], true); p += Record(directory, p, 22, [1], true);
            var positions = new List<(int Position, byte Value)>();
            foreach (string name in (twoClasses ? new[] { "First.bin;1", "Other.bin;1", "LongFirst.bin;1", "LongOther.bin;1" } : new[] { "First.bin;1", "Other.bin;1" }))
            {
                byte[] id = Encoding.BigEndianUnicode.GetBytes(name); positions.Add((p + 33 + id.Length, name.StartsWith("Long") ? (byte)1 : (byte)9)); p += Record(directory, p, 28, id, false);
            }
            Record(directory, p, 22, Encoding.BigEndianUnicode.GetBytes("SameLengthX"), true);
            Frame(image, 22, directory); var expected = (byte[])image.Clone(); foreach (var slot in positions) directory[slot.Position] = slot.Value; Frame(expected, 22, directory);
            string path = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"); File.WriteAllBytes(path, image); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 40,
                [new("/First.bin", 28, 16, null, null)], "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"])
                { DicExactMainInfoLbas = logged ? new HashSet<long> { 22 } : null };
            var result = await new DicJolietIdentifierPaddingRecoveryService().TryRecoverAsync(inspection, path);
            bool accepted = !wrongMd5 && !otherFormatter && !logged;
            Assert.Equal(accepted, result is not null); Assert.Equal(accepted ? expected : image, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, true); }
    }
    private static int Record(byte[] bytes, int p, uint lba, byte[] name, bool directory)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var r = bytes.AsSpan(p, size); r.Clear(); r[0] = (byte)size;
        BinaryPrimitives.WriteUInt32LittleEndian(r[2..], lba); BinaryPrimitives.WriteUInt32BigEndian(r[6..], lba);
        uint length = directory ? 2048u : 16u; BinaryPrimitives.WriteUInt32LittleEndian(r[10..], length); BinaryPrimitives.WriteUInt32BigEndian(r[14..], length);
        r[25] = directory ? (byte)2 : (byte)0; r[28] = 1; r[31] = 1; r[32] = (byte)name.Length; name.CopyTo(r[33..]); return size;
    }
    private static void Frame(byte[] image, int lba, byte[] user) => SkeletonResurrectionService.BuildMode1Sector(lba, user, image.AsSpan(lba * 2352, 2352));
}
