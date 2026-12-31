using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicDirectoryPolicyRecoveryTests
{
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task ConventionalParentIdentifierCanBeRestoredWithEveryHash(bool wrongMd5,bool protectedSector)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var image=new byte[40*2048];Descriptor(image,16,1,20);Descriptor(image,17,2,22);
            var directory=new byte[2048];int p=Record(directory,0,22,2048,[0],8);Record(directory,p,22,2048,[0],8);directory.CopyTo(image,22*2048);
            var expected=(byte[])image.Clone();expected[22*2048+p+33]=1;
            string path=Path.Combine(root,"source.iso"),target=Path.Combine(root,"target.iso");File.WriteAllBytes(path,image);File.WriteAllBytes(target,expected);
            var h=await new HashCalculationService().CalculateAsync(target,new());
            var inspection=new SkeletonInspectionResult(path,"",SkeletonImageKind.Cooked2048,2048,0,40,[],"",0,0,SkeletonSourceKind.DiscImageCreator,h.Hashes["CRC32"],wrongMd5?new string('0',32):h.Hashes["MD5"],h.Hashes["SHA-1"])
            {DicExactMainInfoLbas=protectedSector?new HashSet<long>{22}:null};
            var result=await new DicJolietDirectoryVisibilityRecoveryService().TryRecoverParentIdentifiersAsync(inspection,path);
            bool accept=!wrongMd5&&!protectedSector;Assert.Equal(accept,result is not null);Assert.Equal(accept?expected:image,File.ReadAllBytes(path));
        }
        finally{Directory.Delete(root,true);}
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InternalDirectoryVisibilityRequiresAllHashesAndUnprotectedMetadata(bool wrongMd5, bool protectedSector)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = new byte[40 * 2048]; Descriptor(image, 16, 1, 20); Descriptor(image, 17, 2, 22);
            var j = new byte[2048]; int p = Record(j, 0, 22, 2048, [0], 8); p += Record(j, p, 22, 2048, [1], 8);
            Record(j, p, 24, 2048, Encoding.BigEndianUnicode.GetBytes("Hidden"), 8); j[p + 25] = 3; j.CopyTo(image, 22 * 2048);
            var child = new byte[2048]; p = Record(child, 0, 24, 2048, [0], 8); Record(child, p, 22, 2048, [1], 8); child.CopyTo(image, 24 * 2048);
            var expected = (byte[])image.Clone(); expected[24 * 2048 + 25] = 3; expected[24 * 2048 + 34 + 25] = 3;
            string path = Path.Combine(root, "baseline.iso"), target = Path.Combine(root, "target.iso"); File.WriteAllBytes(path, image); File.WriteAllBytes(target, expected);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            var i = new SkeletonInspectionResult(path, "", SkeletonImageKind.Cooked2048, 2048, 0, 40, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                h.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : h.Hashes["MD5"], h.Hashes["SHA-1"])
                { DicExactMainInfoLbas = protectedSector ? new HashSet<long> { 24 } : null };
            var result = await new DicJolietDirectoryVisibilityRecoveryService().TryRecoverAsync(i, path);
            bool accepted = !wrongMd5 && !protectedSector; Assert.Equal(accepted, result is not null); Assert.Equal(accepted ? expected : image, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DirectoryPoliciesRequireEveryStrongHash(bool padding, bool wrongMd5)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = new byte[40 * 2048]; Descriptor(image, 16, 1, 20); Descriptor(image, 17, 2, 22);
            var primary = image.AsSpan(20 * 2048, 2048).ToArray(); int p = Record(primary, 0, 20, 2048, [0], 8, padding ? 6 : 0);
            p += Record(primary, p, 20, 2048, [1], 8, padding ? 6 : 0); Record(primary, p, 28, 64, "FILE.DAT;1"u8.ToArray(), 8, padding ? 6 : 0);
            primary.CopyTo(image, 20 * 2048);
            var joliet = new byte[2048]; p = Record(joliet, 0, 22, 2048, [0], 8);
            p += Record(joliet, p, 22, 2048, [1], 8);
            Record(joliet, p, padding ? 28u : 24u, padding ? 64u : 2048u,
                Encoding.BigEndianUnicode.GetBytes(padding ? "File.dat;1" : "Child"), 8);
            joliet.CopyTo(image, 22 * 2048);
            var child = new byte[2048]; p = Record(child, 0, 24, 2048, [0], 9); Record(child, p, 22, 2048, [1], 13);
            child.CopyTo(image, 24 * 2048);
            var expected = (byte[])image.Clone();
            if (padding)
            {
                var padded = new byte[2048]; p = Record(padded, 0, 22, 2048, [0], 8, 6);
                p += Record(padded, p, 22, 2048, [1], 8, 6); Record(padded, p, 28, 64, Encoding.BigEndianUnicode.GetBytes("File.dat;1"), 8, 6);
                padded.CopyTo(expected, 22 * 2048);
            }
            else expected[24 * 2048 + 34 + 21] = 9;
            string path = Path.Combine(root, "baseline.iso"), target = Path.Combine(root, "target.iso");
            File.WriteAllBytes(path, image); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Cooked2048, 2048, 0, 40,
                [new("/FILE.DAT", 28, 64, null, null)], "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
            var result = padding ? await new DicJolietRootPaddingRecoveryService().TryRecoverAsync(inspection, path)
                : await new DicJolietParentTimeRecoveryService().TryRecoverAsync(inspection, path);
            Assert.Equal(!wrongMd5, result is not null); Assert.Equal(wrongMd5 ? image : expected, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Descriptor(byte[] image, int lba, byte type, uint root)
    {
        var data = new byte[2048]; data[0] = type; "CD001"u8.CopyTo(data.AsSpan(1)); data[6] = 1;
        if (type == 2) "%/E"u8.CopyTo(data.AsSpan(88));
        Both(data.AsSpan(80), 40); Record(data, 156, root, 2048, [0], 8); data.CopyTo(image, lba * 2048);
    }
    private static int Record(byte[] bytes, int offset, uint lba, uint length, byte[] name, byte hour, int padding = 0)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0) + padding; var r = bytes.AsSpan(offset, size); r.Clear(); r[0] = (byte)size;
        Both(r[2..], lba); Both(r[10..], length); r[18] = 105; r[19] = 5; r[20] = 2; r[21] = hour;
        r[25] = (byte)(length == 2048 ? 2 : 0); r[28] = 1; r[31] = 1; r[32] = (byte)name.Length; name.CopyTo(r[33..]); return size;
    }
    private static void Both(Span<byte> bytes, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
}
