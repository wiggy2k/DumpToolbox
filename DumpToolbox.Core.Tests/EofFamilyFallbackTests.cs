using System.Security.Cryptography;
using System.Text;
namespace DumpToolbox.Core.Tests;
[Collection("Default rule files")]
public sealed class EofFamilyFallbackTests
{
 [Fact]
 public void KnownFamilyProfilesAreHashOnlyAndIncludeCachedPeriodWithoutVersionMatch()
 {
  var rule=new EofSlackRule("RuleA","known","EASY CD CREATOR 5.0 (306)","","CD-RTOS CD-BRIDGE",2688,"HIGH");
  var set=new EofSlackRuleSet("",true,[rule,rule with{Section="RuleB",ApplicationContains="EASY CD CREATOR 5.0 (336)"}],[]);
  Assert.Empty(EofSlackRuleService.FindMatches(set,"CD-RTOS CD-BRIDGE","EASY CD CREATOR 5.1 (060)",""));
  var trials=EofSlackRuleService.FindFamilyHashTrialFallbacks(set,"CD-RTOS CD-BRIDGE","EASY CD CREATOR 5.1 (060)","");
  Assert.Equal(2,trials.Count);Assert.All(trials,r=>Assert.Equal(EofSlackApplyMode.HashTrial,r.ApplyMode));
  Assert.Contains(trials,r=>r.DeltaSectors==2688&&r.BufferSectorCount==28&&r.BufferSectorOffsetStep==-4);
  Assert.Empty(EofSlackRuleService.FindFamilyHashTrialFallbacks(set,"","NERO BURNING ROM",""));
  Assert.Empty(EofSlackRuleService.FindFamilyHashTrialFallbacks(set with{Enabled=false},"","EASY CD CREATOR 5.1 (060)",""));
 }
 [Theory]
 [InlineData("4.2 (292)","CD-RTOS CD-BRIDGE",24,0)]
 [InlineData("5.0 (306)","CD-RTOS CD-BRIDGE",2688,28)]
 [InlineData("5.0 (314)","",2976,31)]
 [InlineData("5.0 (336)","CD-RTOS CD-BRIDGE",2688,28)]
 [InlineData("5.0 (352)","CD-RTOS CD-BRIDGE",10,0)]
 [InlineData("5.2 (056)","CD-RTOS CD-BRIDGE",2592,27)]
 [InlineData("5.2 (056)","",3072,32)]
 [InlineData("5.3 (010)","",10,0)]
 [InlineData("5.3 (071)","",3072,32)]
 [InlineData("5.3 (158)","",10,0)]
 [InlineData("6.0 (171)","",3072,32)]
 [InlineData("6.1 (048)","",3072,32)]
 public void ExistingObservationsRetainTheirPlainRecipeAndReceiveApplicablePhaseCandidate(string version,string system,long delta,int period)
 {
  var set=EofSlackRuleService.Load();string app="EASY CD CREATOR "+version;
  Assert.Contains(EofSlackRuleService.FindMatches(set,system,app,""),r=>r.DeltaSectors==delta);
  var trials=EofSlackRuleService.FindFamilyHashTrialFallbacks(set,system,app,"");
  Assert.Contains(trials,r=>r.DeltaSectors==delta&&r.BufferSectorCount==0);
  if(period>0)Assert.Contains(trials,r=>r.DeltaSectors==delta&&r.BufferSectorCount==period&&r.BufferSectorOffsetStep==-4);
  Assert.All(trials,r=>Assert.Equal(EofSlackApplyMode.HashTrial,r.ApplyMode));
 }
 [Theory][InlineData(false,true)][InlineData(true,true)][InlineData(false,false)][InlineData(true,false)]
 public async Task CrossVersionCachedPhaseRestoresBothKindsOfResidueOnlyWithAllHashes(bool wrongHash,bool mode2)
 {
  string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  try
  {
   const int first=2803,second=5620;var bytes=new byte[(second+1)*2352];
   var pvd=new byte[2048];pvd[0]=1;"CD001"u8.CopyTo(pvd.AsSpan(1));pvd[6]=1;
   if(mode2)Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd,8);Encoding.ASCII.GetBytes("EASY CD CREATOR 5.1 (060)").CopyTo(pvd,574);Frame(bytes,16,pvd,8,mode2);
   var sources=new Dictionary<int,byte[]>();
   foreach(int end in new[]{first,second})
   {
    var donor=new byte[2048];new Random(end).NextBytes(donor);sources[end]=donor;Frame(bytes,end-2688,donor,8,mode2);
    var payload=new byte[2048];Array.Fill(payload,(byte)0x71,0,44);Frame(bytes,end,payload,0x88,mode2);
   }
   var wanted=(byte[])bytes.Clone();
   foreach(int end in new[]{first,second})
   {
    var payload=new byte[2048];Array.Fill(payload,(byte)0x71,0,44);int shift=(end%28)*4;
    var sourceFrame=bytes.AsSpan((end-2688)*2352,2352).ToArray();
    for(int p=44;p<2048;p++){int source=p-shift;payload[p]=source>=0?sources[end][source]:mode2&&source>=-8?sourceFrame[24+source]:(byte)0;}
    Frame(wanted,end,payload,0x88,mode2);
   }
   string image=Path.Combine(root,"rebuilt.bin");File.WriteAllBytes(image,bytes);
   var i=new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,second+1,
    [new("/one.tga",32,(first-32L)*2048+44,null,null),new("/two.tga",first+1,(second-first-1L)*2048+44,null,null)],"",2,0,SkeletonSourceKind.DiscImageCreator)
   {ExpectedImageCrc32=Crc32.Compute(wanted).ToString("x8"),ExpectedImageMd5=wrongHash?new string('0',32):Convert.ToHexString(MD5.HashData(wanted)),ExpectedImageSha1=Convert.ToHexString(SHA1.HashData(wanted))};
   var result=await new DicEofSlackRecoveryService().TryRecoverAsync(i,new Dictionary<string,SkeletonSourceMatch>(),image);
   Assert.Equal(!wrongHash,result is not null);Assert.Equal(wrongHash?bytes:wanted,File.ReadAllBytes(image));
   Assert.Single(Directory.GetFiles(root));
  }
  finally{Directory.Delete(root,true);}
 }
 static void Frame(byte[] image,int lba,byte[] payload,byte submode,bool mode2)
 {
  if(mode2)SkeletonResurrectionService.BuildMode2Form1Sector(lba,payload,0,0,submode,0,image.AsSpan(lba*2352,2352));
  else SkeletonResurrectionService.BuildMode1Sector(lba,payload,image.AsSpan(lba*2352,2352));
 }
}
