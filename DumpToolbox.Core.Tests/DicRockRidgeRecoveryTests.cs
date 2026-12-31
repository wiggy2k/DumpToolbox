using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicRockRidgeRecoveryTests
{
    [Theory]
    [InlineData(2048, "", false)]
    [InlineData(2352, "", false)]
    [InlineData(2048, "wrong strong hash", false)]
    [InlineData(2048, "occupied", false)]
    [InlineData(2048, "protected", false)]
    [InlineData(2048, "mismatched endian", false)]
    [InlineData(2048, "missing root proof", false)]
    [InlineData(2048, "", true)]
    [InlineData(2352, "", true)]
    [InlineData(2352, "wrong strong hash", true)]
    [InlineData(2352, "protected", true)]
    public async Task RootContinuationCandidateRequiresAllHashesAndProvenUnoccupiedGeometry(int size, string obstacle, bool descriptionPeriod)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            Assert.Equal("9B0431A765FE92A2550C923F3BF4AF9E0D4F5B2C", Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(DicRockRidgeRecovery.ExtensionReference())));
            byte[] before = Image(size, false, obstacle == "mismatched endian", descriptionPeriod), target = Image(size, true, obstacle == "mismatched endian", descriptionPeriod);
            string image = Path.Combine(root, "rebuilt.bin"), expected = Path.Combine(root, "expected.bin");
            File.WriteAllBytes(image, before); File.WriteAllBytes(expected, target);
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var entries = obstacle == "occupied" ? new[] { new SkeletonContentEntry("/PAYLOAD", 30, 1, null, null) } : [];
            var inspection = new SkeletonInspectionResult(image, "", size == 2048 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                size, 0, 40, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], obstacle == "wrong strong hash" ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"])
                { DicExactMainInfoLbas = obstacle == "missing root proof" ? new HashSet<long>() : obstacle == "protected" ? new HashSet<long> { 19,30 } : new HashSet<long> { 19 } };
            var result = await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(inspection, image);
            Assert.Equal(obstacle == "", result is not null);
            Assert.Equal(obstacle == "" ? target : before, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(root, true); }
    }

    static byte[] Image(int size, bool reference, bool wrongEndian, bool descriptionPeriod)
    {
        var payloads = Enumerable.Range(0,40).Select(_=>new byte[2048]).ToArray();
        var pvd = payloads[16]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
        Both(pvd.AsSpan(80,8),40); Record(pvd.AsSpan(156),19);
        var directory=payloads[19]; Record(directory,19); directory[0]=69;
        new byte[]{(byte)'S',(byte)'P',7,1,0xBE,0xEF,0}.CopyTo(directory,34);
        directory[41]=(byte)'C';directory[42]=(byte)'E';directory[43]=28;directory[44]=1;
        Both(directory.AsSpan(45,8),30);Both(directory.AsSpan(53,8),0);Both(directory.AsSpan(61,8),(uint)DicRockRidgeRecovery.ExtensionReference(descriptionPeriod).Length);
        if(wrongEndian)directory[52]^=1;
        if(reference)DicRockRidgeRecovery.ExtensionReference(descriptionPeriod).CopyTo(payloads[30],0);
        var result=new byte[40*size];
        for(int lba=0;lba<40;lba++)
            if(size==2048)payloads[lba].CopyTo(result,lba*size);
            else SkeletonResurrectionService.BuildMode1Sector(lba,payloads[lba],result.AsSpan(lba*size,size));
        return result;
    }
    static void Both(Span<byte> data,uint value){BinaryPrimitives.WriteUInt32LittleEndian(data,value);BinaryPrimitives.WriteUInt32BigEndian(data[4..],value);}
    static void Record(Span<byte> record,uint extent){record[0]=34;Both(record[2..10],extent);Both(record[10..18],2048);record[25]=2;record[28]=1;record[31]=1;record[32]=1;}
}
