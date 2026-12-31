using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicCoveredAllocationTests
{
    [Theory]
    [InlineData(0,true)]
    [InlineData(1,false)] // Outside the containing logical file, even inside its final sector.
    [InlineData(2,false)] // Conflicting independent containing payloads.
    [InlineData(3,true)] // Equal independent containing payloads.
    [InlineData(4,false)] // Image-backed input is not ordinary-file evidence.
    [InlineData(5,false)] // Form 2 is not a 2048-byte logical coordinate system.
    [InlineData(6,false)] // XAR changes the physical extent.
    [InlineData(7,false)] // Declared physical span disagrees with logical length.
    [InlineData(8,false)] // Reference filename is outside the ordinary source pool.
    [InlineData(9,false)] // Truncated containing file.
    [InlineData(10,false)] // Native payload hash disagrees.
    [InlineData(11,false)] // Without a strong image target, no optional inference.
    [InlineData(12,false)] // Associated record ambiguity.
    [InlineData(13,false)] // Generated data is not an ordinary containing file.
    [InlineData(14,false)] // Do not change non-DIC source matching.
    public void ReusesOnlyCompleteAgreedOrdinarySubranges(int fault,bool expected)
    {
        string root=Path.Combine(Path.GetTempPath(),"dic-covered-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        string outside=Path.Combine(Path.GetTempPath(),"dic-covered-outside-"+Guid.NewGuid().ToString("N"));
        try
        {
            byte[] data=Enumerable.Range(0,5000).Select(n=>(byte)(n%251)).ToArray();
            string file=Path.Combine(root,"container.dat");File.WriteAllBytes(file,data);
            var container=new SkeletonContentEntry("/CONTAINER.DAT",20,data.Length,null,null,RequiresSource:true);
            var child=new SkeletonContentEntry("/UNKNOWN~1.BIN",21,2000,null,null,RequiresSource:true);
            var donor=new SkeletonSourceMatch(container,file,"",false,"ordinary source","container.dat");
            var matches=new Dictionary<string,SkeletonSourceMatch>{{container.Path,donor}};
            var i=new SkeletonInspectionResult("unused","",SkeletonImageKind.Raw2352,2352,0,100,[container,child],"",0,0,
                SkeletonSourceKind.DiscImageCreator,ExpectedImageCrc32:"12345678",ExpectedImageSha1:new string('1',40));
            switch(fault)
            {
                case 1:child=child with{ExtentLba=22};break;
                case 2:
                case 3:
                    var second=(byte[])data.Clone();if(fault==2)second[2048]^=1;
                    string other=Path.Combine(root,"other.dat");File.WriteAllBytes(other,second);
                    var otherEntry=container with{Path="/OTHER.DAT"};matches[otherEntry.Path]=new(otherEntry,other,"",false);break;
                case 4:matches[container.Path]=donor with{SourceImageLba=20,SourceLength=data.Length};break;
                case 5:child=child with{ContainsMode2Form2=true};break;
                case 6:child=child with{IsoRecordExtentLba=20};break;
                case 7:child=child with{PhysicalSectorCount=2};break;
                case 8:File.WriteAllBytes(outside,data);matches[container.Path]=donor with{SourcePath=outside};break;
                case 9:File.WriteAllBytes(file,data[..^1]);break;
                case 10:child=child with{Sha1=new string('0',40)};break;
                case 11:i=i with{ExpectedImageSha1=null};break;
                case 12:child=child with{IsoFileFlags=4};break;
                case 13:matches[container.Path]=donor with{GeneratedPayload=data};break;
                case 14:i=i with{SourceKind=SkeletonSourceKind.Redumper};break;
            }
            i=i with{Entries=new[]{container,child}};
            SkeletonResurrectionService.MatchDicCoveredAllocationPayloads(i,matches,root,default);
            Assert.Equal(expected,matches.ContainsKey(child.Path));
            if(expected)
            {
                var match=matches[child.Path];Assert.Equal(data.AsSpan(2048,2000).ToArray(),match.GeneratedPayload);
                Assert.Null(match.SourceRelativePath);Assert.Null(match.SourceImageLba);
                Assert.Equal(SkeletonResurrectionService.CoveredDicAllocationMatchMethod,match.MatchMethod);
                Assert.Equal(Convert.ToHexString(SHA1.HashData(match.GeneratedPayload!)).ToLowerInvariant(),match.Sha1);
            }
        }
        finally{Directory.Delete(root,true);if(File.Exists(outside))File.Delete(outside);}
    }
}
