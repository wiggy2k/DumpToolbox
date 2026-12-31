namespace DumpToolbox.Core.Tests;

public sealed class DicPersonalScribeTests
{
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(true,true)]
    public async Task PersonalScribeTemplateMustMatchAllHashes(bool raw, bool wrongSha1)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            int size=raw?2352:2048;var baseline=new byte[40*size];
            if(raw)for(int l=0;l<40;l++)SkeletonResurrectionService.BuildMode1Sector(l,new byte[2048],baseline.AsSpan(l*size,size));
            var expected=(byte[])baseline.Clone();var payload=new byte[2048];
            "Produced by Meridian Data, Inc. Personal Scribe v1.1 copyright 1993"u8.CopyTo(payload);
            if(raw)SkeletonResurrectionService.BuildMode1Sector(15,payload,expected.AsSpan(15*size,size));else payload.CopyTo(expected,15*size);
            string path=Path.Combine(root,"baseline.bin"),target=Path.Combine(root,"target.bin");File.WriteAllBytes(path,baseline);File.WriteAllBytes(target,expected);
            var h=await new HashCalculationService().CalculateAsync(target,new());
            var i=new SkeletonInspectionResult(path,"",raw?SkeletonImageKind.Raw2352:SkeletonImageKind.Cooked2048,size,0,40,[],"",0,0,SkeletonSourceKind.DiscImageCreator,h.Hashes["CRC32"],h.Hashes["MD5"],wrongSha1?new string('0',40):h.Hashes["SHA-1"]);
            var result=await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(i,path);
            Assert.Equal(!wrongSha1,result is not null);Assert.Equal(wrongSha1?baseline:expected,File.ReadAllBytes(path));
            if(result is not null)Assert.Contains("Personal Scribe",result.Pattern);
        }
        finally {Directory.Delete(root,true);}
    }
}
