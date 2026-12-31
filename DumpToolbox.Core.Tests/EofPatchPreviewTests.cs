using System.Reflection;
using System.Text;
namespace DumpToolbox.Core.Tests;
[Collection("Default rule files")]
public sealed class EofPatchPreviewTests
{
    [Theory]
    [InlineData(0,false)]
    [InlineData(1,false)]
    [InlineData(2,false)]
    [InlineData(1,true)]
    [InlineData(2,true)]
    public void PatchPreviewMatchesPhysicalPassIncludingEarlierEofDependencies(int mode,bool protectedSource)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            int size=mode==0?2048:2352;var image=new byte[83*size];
            void Put(int lba,byte[] payload)
            {
                if(mode==0)payload.CopyTo(image,lba*size);
                else if(mode==1)SkeletonResurrectionService.BuildMode1Sector(lba,payload,image.AsSpan(lba*size,size));
                else SkeletonResurrectionService.BuildMode2Form1Sector(lba,payload,0,0,8,0,image.AsSpan(lba*size,size));
            }
            for(int l=0;l<83;l++)Put(l,new byte[2048]);
            var pvd=new byte[2048];pvd[0]=1;"CD001"u8.CopyTo(pvd.AsSpan(1));pvd[6]=1;Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd,8);Encoding.ASCII.GetBytes("EASY CD CREATOR 4.2 (292)").CopyTo(pvd,574);Put(16,pvd);
            var donor=new byte[2048];new Random(992).NextBytes(donor);Put(32,donor);
            var live=new byte[2048];Array.Fill(live,(byte)71,0,64);Put(56,live);Put(80,live);
            string baseline=Path.Combine(root,"baseline.bin"),physical=Path.Combine(root,"physical.bin");File.WriteAllBytes(baseline,image);File.WriteAllBytes(physical,image);
            var inspection=new SkeletonInspectionResult(baseline,"",mode==0?SkeletonImageKind.Cooked2048:SkeletonImageKind.Raw2352,size,0,83,
                [new("/first",56,64,null,null),new("/second",80,64,null,null)],"",2,0,SkeletonSourceKind.DiscImageCreator,"00000000",new string('0',32),new string('0',40));
            if(protectedSource)inspection=inspection with{DicExactRawSectorOverrides=new Dictionary<long,byte[]>{{56,image.AsSpan(56*size,size).ToArray()}}};
            var rules=EofSlackRuleService.Load();var rule=EofSlackRuleService.FindMatches(rules,"CD-RTOS CD-BRIDGE","EASY CD CREATOR 4.2 (292)","").First(r=>r.DeltaSectors==24&&r.BufferSectorCount==0);
            var matches=new Dictionary<string,SkeletonSourceMatch>();
            typeof(SkeletonResurrectionService).GetMethod("ApplyMasteringEofResidueRule",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[inspection,matches,physical,rule,null,CancellationToken.None]);
            var preview=SkeletonResurrectionService.PreviewEofSlackCandidates(inspection,matches,baseline).FirstOrDefault(p=>p.Pattern.Contains($"[{rule.Section}]"));
            if(!protectedSource)Assert.NotNull(preview.Patches);
            var reconstructed=(byte[])image.Clone();foreach(var p in preview.Patches??Array.Empty<ImageBytePatch>()){Assert.Equal(image.AsSpan((int)p.Offset,p.Original.Length).ToArray(),p.Original);p.Replacement.CopyTo(reconstructed,(int)p.Offset);}
            Assert.Equal(File.ReadAllBytes(physical),reconstructed);Assert.Equal(image,File.ReadAllBytes(baseline));
            int user=mode==0?0:mode==1?16:24;Assert.Equal(protectedSource?new byte[1984]:donor[64..],reconstructed.AsSpan(80*size+user+64,1984).ToArray());
        }
        finally{Directory.Delete(root,true);}
    }
}
