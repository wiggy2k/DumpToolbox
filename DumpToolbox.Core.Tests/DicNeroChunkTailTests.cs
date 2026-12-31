using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace DumpToolbox.Core.Tests;

public sealed class DicNeroChunkTailTests
{
    [Fact]
    public void FooterFieldsFollowPhysicalGeometry()
    {
        var payload=DicNeroChunkTailRecovery.BuildPayload(200);
        Assert.Equal("CUES",Encoding.ASCII.GetString(payload,0,4));
        Assert.Equal(new byte[]{0x41,0xaa,1,0,0,0,4,0x50},payload[32..40]);
        Assert.Equal("DAOI",Encoding.ASCII.GetString(payload,40,4));
        Assert.Equal(2048,BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(82)));
        Assert.Equal(150u*2048,BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(92)));
        Assert.Equal(350u*2048,BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(96)));
        Assert.Equal(349u*2048,BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(124)));
        Assert.Equal(0,payload.AsSpan(128).IndexOfAnyExcept((byte)0)<0?0:1);
    }

    [Theory]
    [InlineData(false,false,false)]
    [InlineData(true,false,false)]
    [InlineData(false,true,false)]
    [InlineData(false,false,true)]
    public async Task FooterNeedsGeometryAndEverySuppliedHash(bool wrongHash,bool wrongGeometry,bool protectedSector)
    {
        string path=Path.GetTempFileName();
        try
        {
            var image=new byte[200*2352];var pvd=new byte[2048];pvd[0]=1;"CD001"u8.CopyTo(pvd.AsSpan(1));pvd[6]=1;
            uint volume=wrongGeometry?197u:198u;BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80),volume);BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(84),volume);
            Encoding.ASCII.GetBytes("NERO BURNING ROM").CopyTo(pvd,574);
            for(int lba=0;lba<200;lba++)SkeletonResurrectionService.BuildMode1Sector(lba,lba==16?pvd:new byte[2048],image.AsSpan(lba*2352,2352));
            var expected=(byte[])image.Clone();SkeletonResurrectionService.BuildMode1Sector(199,DicNeroChunkTailRecovery.BuildPayload(200),expected.AsSpan(199*2352,2352));
            File.WriteAllBytes(path,image);
            var entry=new SkeletonContentEntry("/FILE.BIN",20,23*2048,null,null);
            var inspection=new SkeletonInspectionResult(path,"",SkeletonImageKind.Raw2352,2352,0,200,[entry],"",1,0,SkeletonSourceKind.DiscImageCreator)
            {
                ExpectedImageCrc32=Crc32.Compute(expected).ToString("x8"),ExpectedImageMd5=wrongHash?new string('0',32):Convert.ToHexString(MD5.HashData(expected)),ExpectedImageSha1=Convert.ToHexString(SHA1.HashData(expected)),
                DicExactZeroSectorLbas=protectedSector?new HashSet<long>{199}:null
            };
            var result=await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(inspection,path);
            bool match=!wrongHash&&!wrongGeometry&&!protectedSector;
            Assert.Equal(match,result is not null);Assert.Equal(match?expected:image,File.ReadAllBytes(path));
        }
        finally{File.Delete(path);}
    }
}
