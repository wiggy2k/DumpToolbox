using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class XaAddressBiasTests
{
    [Theory]
    [InlineData(false,false,0)]
    [InlineData(true,false,0)]
    [InlineData(false,true,0)]
    [InlineData(false,false,2)]
    public async Task AbsoluteFilesystemAddressesNeedCorroborationAndEveryHash(bool wrongHash,bool invalidTable,int zeroTail)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            const int sectors=25,bias=300;var iso=new byte[sectors*2048];
            void Both(int offset,uint value){BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(offset),value);BinaryPrimitives.WriteUInt32BigEndian(iso.AsSpan(offset+4),value);}
            void Record(int offset,byte identifier){iso[offset]=34;Both(offset+2,bias+19);Both(offset+10,2048);iso[offset+25]=2;iso[offset+28]=1;iso[offset+31]=1;iso[offset+32]=1;iso[offset+33]=identifier;}
            int p=16*2048;iso[p]=1;"CD001"u8.CopyTo(iso.AsSpan(p+1));iso[p+6]=1;Both(p+80,sectors);Both(p+132,10);BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(p+140),bias+20);Record(p+156,0);
            iso[17*2048]=255;"CD001"u8.CopyTo(iso.AsSpan(17*2048+1));iso[17*2048+6]=1;
            Record(19*2048,0);Record(19*2048+34,1);p=20*2048;iso[p]=1;BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(p+2),bias+19);iso[p+6]=1;iso[p+8]=invalidTable?(byte)7:(byte)0;
            var expected=new byte[sectors*2352];var baseline=new byte[expected.Length];
            for(int lba=0;lba<sectors;lba++){SkeletonResurrectionService.BuildMode2Form1Sector(lba+bias,iso.AsSpan(lba*2048,2048),0,0,lba>=sectors-zeroTail?(byte)0:(byte)8,0,expected.AsSpan(lba*2352,2352));SkeletonResurrectionService.BuildMode2Form1Sector(lba,iso.AsSpan(lba*2048,2048),0,0,8,0,baseline.AsSpan(lba*2352,2352));}
            string input=Path.Combine(root,"input.iso"),output=Path.Combine(root,"output.bin");File.WriteAllBytes(input,iso);
            var target=new HashTarget(expected.Length,Crc32.Compute(expected),wrongHash?new string('0',32):Convert.ToHexString(MD5.HashData(expected)),Sha1:Convert.ToHexString(SHA1.HashData(expected)));
            await new Iso2BinService().ConvertAsync(input,output,Iso2BinModeSelection.Mode2Form1,target:target);
            Assert.Equal(!wrongHash&&!invalidTable?expected:baseline,File.ReadAllBytes(output));Assert.Equal(iso,File.ReadAllBytes(input));
        }
        finally{Directory.Delete(root,true);}
    }
}
