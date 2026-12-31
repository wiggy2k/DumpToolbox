namespace DumpToolbox.Core.Tests;

public sealed class DicMode1PayloadXorOverheadRecoveryTests
{
    [Theory]
    [InlineData(1, "none")][InlineData(150, "none")][InlineData(255, "none")]
    [InlineData(150, "MD5")][InlineData(150, "SHA-1")][InlineData(150, "no strong hash")]
    [InlineData(150, "missing fault")][InlineData(150, "capture")][InlineData(150, "noncanonical baseline")]
    [InlineData(150, "mode2")][InlineData(150, "size")]
    public async Task SolvesOnlyOneSharedEncoderByteAndRequiresEveryHash(int value, string obstacle)
    {
        string root=Path.Combine(Path.GetTempPath(),"DicEncoderInput-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var before=new byte[40*2352];var target=new byte[before.Length];
            for(int lba=0;lba<40;lba++)
            {
                byte[] data=new byte[2048];new Random(lba+713).NextBytes(data);
                SkeletonResurrectionService.BuildMode1Sector(lba,data,before.AsSpan(lba*2352,2352));
                byte[] encoded=data.ToArray();if(lba is 3 or 25)for(int n=0;n<encoded.Length;n++)encoded[n]^=(byte)value;
                SkeletonResurrectionService.BuildMode1Sector(lba,encoded,target.AsSpan(lba*2352,2352));
                data.CopyTo(target,lba*2352+16); // Independent encoder-input model, actual file data unchanged.
            }
            string image=Path.Combine(root,"rebuilt.bin"),wanted=Path.Combine(root,"target.bin");File.WriteAllBytes(wanted,target);
            var h=await new HashCalculationService().CalculateAsync(wanted,new());
            var i=new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,40,[],"",0,0,SkeletonSourceKind.DiscImageCreator,
                h.Hashes["CRC32"],h.Hashes["MD5"],h.Hashes["SHA-1"],[],DicUnresolvedEccEdcMismatchLbas:new HashSet<long>{3,25});
            if(obstacle=="MD5")i=i with{ExpectedImageMd5=new string('0',32)};
            if(obstacle=="SHA-1")i=i with{ExpectedImageSha1=new string('0',40)};
            if(obstacle=="no strong hash")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};
            if(obstacle=="missing fault")i=i with{DicUnresolvedEccEdcMismatchLbas=new HashSet<long>{3}};
            if(obstacle=="capture")i=i with{DicExactMainInfoLbas=new HashSet<long>{3}};
            if(obstacle=="noncanonical baseline")before[3*2352+2064]^=1;
            if(obstacle=="mode2")before[3*2352+15]=2;
            if(obstacle=="size")i=i with{SectorCount=41};
            File.WriteAllBytes(image,before);
            bool matched;
            if(obstacle=="none")
            {
                var baseline=await new HashCalculationService().CalculateAsync(image,new());
                matched=await new DicRebuildRecoveryService().TryRecoverAsync(i,new(image,0,0,before.Length),new Dictionary<string,SkeletonSourceMatch>(),"",new(false,0,0,0,"no namespace",[]),false,baseline)==true;
            }
            else matched=await new DicMode1PayloadXorOverheadRecoveryService().TryRecoverAsync(i,image) is not null;
            Assert.Equal(obstacle=="none",matched);Assert.Equal(matched?target:before,File.ReadAllBytes(image));
            Assert.Empty(Directory.GetFiles(root,"*.payload-xor-overhead"));
            if(matched)for(int lba=0;lba<40;lba++)Assert.Equal(before.AsSpan(lba*2352,2064).ToArray(),target.AsSpan(lba*2352,2064).ToArray());
        }
        finally
        {
            string prefix=Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            if(!Path.GetFullPath(root).StartsWith(prefix,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Fixture escaped temp");
            Directory.Delete(root,true);
        }
    }
}
