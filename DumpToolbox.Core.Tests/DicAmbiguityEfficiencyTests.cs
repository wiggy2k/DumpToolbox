using System.Buffers.Binary;
namespace DumpToolbox.Core.Tests;
public sealed class DicAmbiguityEfficiencyTests
{
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(true,true)]
    public async Task TwentyFourAssignmentsUseOneBaselineAndRequireStrongHashes(bool wrongHash,bool baselineAlreadyCorrect)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));string source=Path.Combine(root,"rsc");Directory.CreateDirectory(source);
        try
        {
            var image=Image();string skeleton=Path.Combine(root,"image.iso"),target=Path.Combine(root,"target.iso");File.WriteAllBytes(skeleton,image);
            var entries=new List<SkeletonContentEntry>{new("/RSC/ANCHOR.TXT",30,1,null,null,RequiresSource:true)};
            string anchor=Path.Combine(source,"anchor.txt");File.WriteAllBytes(anchor,[42]);
            var data=Enumerable.Range(0,4).Select(n=>new byte[]{(byte)(n+1),2,3,4}).ToArray();
            for(int n=0;n<4;n++){File.WriteAllBytes(Path.Combine(source,$"longname_{(char)('a'+n)}.dat"),data[n]);entries.Add(new($"/RSC/LONGNA~{n+1}.DAT",(uint)(31+n),4,null,null,RequiresSource:true));}
            var expected=(byte[])image.Clone();expected[30*2048]=42;int[] order=baselineAlreadyCorrect?[0,1,2,3]:[2,0,3,1];for(int n=0;n<4;n++)data[order[n]].CopyTo(expected,(31+n)*2048);File.WriteAllBytes(target,expected);
            var hashes=await new HashCalculationService().CalculateAsync(target,new());
            var inspection=new SkeletonInspectionResult(skeleton,"",SkeletonImageKind.Cooked2048,2048,0,40,entries,"",5,0,SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"],wrongHash?new string('0',32):hashes.Hashes["MD5"],hashes.Hashes["SHA-1"]);
            var matches=new Dictionary<string,SkeletonSourceMatch>{{entries[0].Path,new(entries[0],anchor,"",false,"Joliet path -> DIC primary ISO9660 record + exact size","rsc/anchor.txt")}};
            var messages=new List<string>();var result=await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection,matches,root,progress:new Inline(messages.Add));
            Assert.Equal(!wrongHash,result is not null);Assert.Single(messages,s=>s.Contains("Building one payload baseline"));
            Assert.Contains(messages,s=>s.Contains("24 possible assignments"));Assert.DoesNotContain(messages,s=>s.Contains("Joliet naming combination"));
            if(baselineAlreadyCorrect&&!wrongHash)Assert.Contains(messages,s=>s.Contains("no additional candidate copies"));
            Assert.Equal(image,File.ReadAllBytes(skeleton));Assert.Single(matches);
            if(result is not null){Assert.Equal(expected,File.ReadAllBytes(result.VerifiedImagePath));File.Delete(result.VerifiedImagePath);}
            Assert.Empty(Directory.GetFiles(root,".dic-ambiguity-*"));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task UnchangedSoleAssignmentSkipsDisposableRebuildWithoutPromotingMatches()
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));string source=Path.Combine(root,"rsc");Directory.CreateDirectory(source);
        try
        {
            string skeleton=Path.Combine(root,"image.iso");var image=Image();File.WriteAllBytes(skeleton,image);
            string a=Path.Combine(source,"longname_a.dat"),b=Path.Combine(source,"longname_b.dat");File.WriteAllBytes(a,[1,2,3,4]);File.WriteAllBytes(b,[5,6,7,8]);
            var one=new SkeletonContentEntry("/RSC/LONGNA~1.DAT",31,4,null,null,RequiresSource:true);var two=new SkeletonContentEntry("/RSC/LONGNAME_B.DAT",32,4,null,null,RequiresSource:true);
            var matches=new Dictionary<string,SkeletonSourceMatch>{{one.Path,new(one,a,"",false,"Joliet collision alias -> DIC primary ISO9660 record + exact unique size","rsc/longname_a.dat")},{two.Path,new(two,b,"",false,"Joliet path -> DIC primary ISO9660 record + exact size","rsc/longname_b.dat")}};
            var inspection=new SkeletonInspectionResult(skeleton,"",SkeletonImageKind.Cooked2048,2048,0,40,[one,two],"",2,0,SkeletonSourceKind.DiscImageCreator,"00000000",new string('0',32),new string('0',40));
            var messages=new List<string>();var result=await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection,matches,root,progress:new Inline(messages.Add));
            Assert.Null(result);Assert.Contains(messages,s=>s.Contains("Skipping a duplicate verification image"));Assert.DoesNotContain(messages,s=>s.Contains("Building one payload baseline"));
            Assert.Equal(image,File.ReadAllBytes(skeleton));Assert.DoesNotContain(matches.Values,m=>m.MatchMethod.Contains("whole-image hash-verified"));Assert.Empty(Directory.GetFiles(root,".dic-ambiguity-*"));
        }
        finally{Directory.Delete(root,true);}
    }
    private static byte[] Image()
    {
        var b=new byte[40*2048];b[16*2048]=1;"CD001"u8.CopyTo(b.AsSpan(16*2048+1));b[16*2048+6]=1;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16*2048+80),40);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16*2048+84),40);
        b[17*2048]=255;"CD001"u8.CopyTo(b.AsSpan(17*2048+1));b[17*2048+6]=1;return b;
    }
    private sealed class Inline(Action<string> report):IProgress<string>{public void Report(string value)=>report(value);}
}
