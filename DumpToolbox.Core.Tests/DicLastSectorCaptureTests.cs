using System.Text;
namespace DumpToolbox.Core.Tests;
public sealed class DicLastSectorCaptureTests
{
    [Theory]
    [InlineData(0xe1,true,"valid")]
    [InlineData(0xc2,true,"valid")]
    [InlineData(0xc2,false,"valid")]
    [InlineData(0xe1,true,"truncated")]
    [InlineData(0xe1,true,"wrong address")]
    [InlineData(0xe1,true,"wrong label")]
    public void RequiresNamedCompleteAddressedRawCapture(int mode,bool scrambled,string scenario)
    {
        string file=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+"_mainInfo.txt");
        try
        {
            var frame=new byte[2352];var payload=new byte[2048];new Random(771).NextBytes(payload);
            if((mode&31)==1)SkeletonResurrectionService.BuildMode1Sector(31,payload,frame);
            else SkeletonResurrectionService.BuildMode2Form1Sector(31,payload,0,0,0,0,frame);
            frame[15]=(byte)mode;frame[2349]^=17;var expected=(byte[])frame.Clone();
            if(scenario=="wrong address")frame[14]^=1;
            if(scrambled)CdPregapScrambleService.ScrambleSectorInPlace(frame);
            var s=new StringBuilder("========== "+(scenario=="wrong label"?"Arbitrary Buffer":"Last Sector")+" ==========\n========== LBA[000031, 0x0001f]: Main Channel ==========\n");
            for(int p=0;p<(scenario=="truncated"?2048:2352);p+=16)s.AppendLine($"{p:X4} : "+string.Join(" ",frame.Skip(p).Take(16).Select(b=>b.ToString("X2"))));
            File.WriteAllText(file,s.ToString());var result=DicLogImportService.ReadLastSectorCapture(file,31);
            if(scenario=="valid")Assert.Equal(expected,result);else Assert.Null(result);
            var inspection=new SkeletonInspectionResult("","",SkeletonImageKind.Raw2352,2352,0,32,[],"",0,0,CompanionPaths:[file]);
            // Raw capture bytes must not leak into the cooked-metadata evidence map.
            if(scenario!="wrong label")Assert.DoesNotContain(31L,DicLogImportService.ReadFillEvidence(inspection,CancellationToken.None).Keys);
        }
        finally{File.Delete(file);}
    }
}
