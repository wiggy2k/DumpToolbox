namespace DumpToolbox.Core.Tests;
public sealed class DicJolietSearchFeasibilityTests
{
    [Theory]
    [InlineData("missing", true)]
    [InlineData("present", false)]
    [InlineData("raw capture", false)]
    [InlineData("mainInfo", false)]
    [InlineData("header", false)]
    [InlineData("footer", false)]
    [InlineData("unrelated footer", true)]
    public void UsesLoggedClassAndActualModeEvidence(string scenario, bool blocked)
    {
        string image=Path.GetTempFileName();
        try
        {
            var bytes=new byte[2352]; bytes[15]=scenario=="present"?(byte)0xe1:(byte)1; File.WriteAllBytes(image,bytes);
            var inspection=new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,100,1,[],"",0,0,SkeletonSourceKind.DiscImageCreator)
                {DicBlockIndicatorLbas=new HashSet<long>{100}};
            if(scenario=="raw capture")inspection=inspection with{DicExactRawSectorOverrides=new Dictionary<long,byte[]>{{100,bytes}}};
            if(scenario=="mainInfo")inspection=inspection with{DicExactMainInfoLbas=new HashSet<long>{100}};
            var replacement=(byte[])bytes.Clone();replacement[15]=0xe1;
            if(scenario=="header")inspection=inspection with{DicRawHeaderOverrides=new Dictionary<long,byte[]>{{100,[0,2,0,0xe1]}}};
            ImageBytePatch[] patches=scenario=="footer"?[new(15,[1],[0xe1])]:scenario=="unrelated footer"?[new(16,[0],[0xe1])]:[];
            Assert.Equal(blocked?100L:null,DicJolietSearchFeasibility.FindMissingBlockIndicator(inspection,image,patches));
        }
        finally{File.Delete(image);}
    }
    [Fact]
    public async Task SharedPipelineSkipsMetadataTrialsWhenModeClassCannotBeReproduced()
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string image=Path.Combine(root,"rebuilt.bin");var bytes=new byte[32*2352];
            for(int l=0;l<32;l++)SkeletonResurrectionService.BuildMode1Sector(l,new byte[2048],bytes.AsSpan(l*2352,2352));
            File.WriteAllBytes(image,bytes);
            var inspection=new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,32,[],"",0,0,SkeletonSourceKind.DiscImageCreator)
                {DicBlockIndicatorLbas=new HashSet<long>{30},ExpectedImageCrc32="00000000",ExpectedImageMd5=new string('0',32)};
            var messages=new List<string>();var hashes=await new HashCalculationService().CalculateAsync(image,new());
            var result=await new DicRebuildRecoveryService().TryRecoverAsync(inspection,new(image,0,0,bytes.Length),
                new Dictionary<string,SkeletonSourceMatch>(),root,new(true,0,0,0,"test",[]),false,hashes,
                new Inline(messages.Add));
            Assert.False(result);Assert.Contains(messages,s=>s.StartsWith("JOLIET VARIATIONS SKIPPED:"));
            Assert.Equal(bytes,File.ReadAllBytes(image));
        }
        finally{Directory.Delete(root,true);}
    }
    private sealed class Inline(Action<string> action):IProgress<string>{public void Report(string text)=>action(text);}
}
