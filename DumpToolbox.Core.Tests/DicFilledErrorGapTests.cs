using System.Security.Cryptography;
namespace DumpToolbox.Core.Tests;

public sealed class DicFilledErrorGapTests
{
    [Theory]
    [InlineData(0x58,false,false,true)]
    [InlineData(0x6b,false,false,true)]
    [InlineData(0x58,true,false,true)]
    [InlineData(0x58,false,true,true)]
    [InlineData(0x58,false,false,false)]
    public async Task GapUsesMatchedFileBytesAndCombinesWithLoggedDamagedBodies(byte fill,bool wrongHash,bool protectedGap,bool supplySource)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var baseline=new byte[24*2352];var filled=Enumerable.Repeat(fill,2048).ToArray();
            for(int lba=0;lba<24;lba++)SkeletonResurrectionService.BuildMode1Sector(lba is >=10 and <=19?9:lba,lba is 21 or 22?filled:new byte[2048],baseline.AsSpan(lba*2352,2352));
            var expected=(byte[])baseline.Clone();
            for(int lba=10;lba<=19;lba++)expected.AsSpan(lba*2352+16,2336).Clear();
            foreach(int lba in new[]{8,9})SkeletonResurrectionService.BuildMode1Sector(lba,filled,expected.AsSpan(lba*2352,2352));
            string image=Path.Combine(root,"output.bin"),source=Path.Combine(root,"B.BIN");File.WriteAllBytes(image,baseline);
            using(var file=File.Create(source))for(int lba=10;lba<=22;lba++)file.Write(baseline,lba*2352+16,2048);
            var a=new SkeletonContentEntry("/A.BIN",1,7*2048,null,null);var b=new SkeletonContentEntry("/B.BIN",10,13*2048,null,null);
            var inspection=new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,24,[a,b],"",2,0,SkeletonSourceKind.DiscImageCreator)
            {
                DicUnresolvedEccEdcMismatchLbas=Enumerable.Range(10,10).Select(i=>(long)i).ToHashSet(),
                DicExactZeroSectorLbas=protectedGap?new HashSet<long>{9}:null,
                ExpectedImageCrc32=Crc32.Compute(expected).ToString("x8"),ExpectedImageMd5=wrongHash?new string('0',32):Convert.ToHexString(MD5.HashData(expected)),ExpectedImageSha1=Convert.ToHexString(SHA1.HashData(expected))
            };
            IReadOnlyDictionary<string,SkeletonSourceMatch>? matches=supplySource?new Dictionary<string,SkeletonSourceMatch>{{b.Path,new(b,source,"",false)}}:null;
            var result=await new DicRawErrorRecoveryService().TryRecoverAsync(inspection,image,matches:matches);
            bool match=supplySource&&!wrongHash&&!protectedGap;
            Assert.Equal(match,result is not null);Assert.Equal(match?expected:baseline,File.ReadAllBytes(image));
        }
        finally{Directory.Delete(root,true);}
    }
}
