using System.Buffers.Binary;
using System.Text;
namespace DumpToolbox.Core.Tests;
public sealed class DicCeQuadratBridgeReplayTests
{
 [Fact] public void FinalSectorReusesPriorSuffixAfterOneZeroPair()
 {
  var pairs=Enumerable.Range(0,363).Select(n=>((uint)(1000+n),(uint)(2000+n))).ToArray();
  var bridge=DicLogImportService.BuildCeQuadratJolietLinkTablePayload(pairs,2)!;var before=(byte[])bridge.Clone();
  var replay=DicCeQuadratBridgeReplayRecoveryService.BuildReusedFinalSector(bridge)!;const int end=48+363*8;
  Assert.Equal(before,bridge);Assert.Equal(bridge[..(end+8)],replay[..(end+8)]);
  Assert.Equal(bridge[(end+8-2048)..2048],replay[(end+8)..]);
  Assert.Null(DicCeQuadratBridgeReplayRecoveryService.BuildReusedFinalSector(replay));
  Assert.Null(DicCeQuadratBridgeReplayRecoveryService.BuildReusedFinalSector(new byte[2048]));
  bridge[end]=1;Assert.Null(DicCeQuadratBridgeReplayRecoveryService.BuildReusedFinalSector(bridge));
 }
 [Theory][InlineData(1,false,false)][InlineData(2,false,false)][InlineData(1,true,false)][InlineData(1,true,true)]
 public async Task CombinesPaddingAndMetadataButRequiresEveryHash(int mode,bool pad,bool wrong)
 {
  string dir=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
  try{
   int u=mode==1?16:24;var image=Image(mode);var target=(byte[])image.Clone();var bridge=new byte[4096];
   for(int n=0;n<2;n++)image.AsSpan((19+n)*2352+u,2048).CopyTo(bridge.AsSpan(n*2048));
   DicCeQuadratBridgeReplayRecoveryService.BuildReusedFinalSector(bridge)!.AsSpan(2048).CopyTo(target.AsSpan(20*2352+u,2048));
   if(pad){target[22*2352+u+105]=83;target[22*2352+u+143]=83;}
   target[63*2352+u+20]=71;foreach(int l in new[]{20,22,63})SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(l*2352,2352));
   ImageBytePatch footer=new(63*2352,image.AsSpan(63*2352,2352).ToArray(),target.AsSpan(63*2352,2352).ToArray());
   string path=Path.Combine(dir,"baseline.bin"),expected=Path.Combine(dir,"expected.bin");File.WriteAllBytes(path,image);File.WriteAllBytes(expected,target);
   var hash=await new HashCalculationService().CalculateAsync(expected,new());var i=Inspection(path)with{ExpectedImageCrc32=hash.Hashes["CRC32"],ExpectedImageMd5=wrong?new string('0',32):hash.Hashes["MD5"],ExpectedImageSha1=hash.Hashes["SHA-1"]};
   var actual=await new DicCeQuadratBridgeReplayRecoveryService().TryRecoverAsync(i,path,metadataPatches:[footer]);
   Assert.Equal(!wrong,actual is not null);Assert.Equal(wrong?image:target,File.ReadAllBytes(path));Assert.Empty(Directory.GetFiles(dir,"*.cequadrat-bridge-candidate"));
  }finally{Directory.Delete(dir,true);}
 }
 [Theory][InlineData(true,false)][InlineData(false,true)]public void CapturesOrLiveFilesAreProtected(bool captured,bool live)
 {
  string path=Path.GetTempFileName();try{File.WriteAllBytes(path,Image(1));var i=Inspection(path)with{DicExactMainInfoLbas=captured?new HashSet<long>{20}:null,Entries=live?[new("live",20,2048,null,null)]:[]};Assert.Empty(DicCeQuadratBridgeReplayRecoveryService.Preview(i,path));}finally{File.Delete(path);}
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task FiniteStartupSeedExpiresAfterInitialOccurrenceAndPowerOfTwoReuses(bool wrong)
 {
  string dir=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
  try{
   var image=Image(1);image.AsSpan(22*2352+16,2048).Clear();
   void Populate(){var d=image.AsSpan(22*2352+16,2048);Record(d,[0],2);Record(d[34..],[1],2);
    for(int n=0;n<34;n++)Record(d[(68+n*38)..],Encoding.BigEndianUnicode.GetBytes(n.ToString("D2")),0);}
   Populate();
   SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(22*2352,2352));
   var target=(byte[])image.Clone();var bridge=new byte[4096];for(int n=0;n<2;n++)image.AsSpan((19+n)*2352+16,2048).CopyTo(bridge.AsSpan(n*2048));
   DicCeQuadratBridgeReplayRecoveryService.BuildReusedFinalSector(bridge)!.AsSpan(2048).CopyTo(target.AsSpan(20*2352+16,2048));
   for(int n=0;n<33;n++)target[22*2352+16+68+n*38+37]=83;
   foreach(int l in new[]{20,22})SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(l*2352,2352));
   string path=Path.Combine(dir,"baseline.bin"),expected=Path.Combine(dir,"target.bin");File.WriteAllBytes(path,image);File.WriteAllBytes(expected,target);
   var h=await new HashCalculationService().CalculateAsync(expected,new());var i=Inspection(path)with{ExpectedImageCrc32=h.Hashes["CRC32"],ExpectedImageMd5=wrong?new string('0',32):h.Hashes["MD5"],ExpectedImageSha1=h.Hashes["SHA-1"]};
   var bridgeOnly=DicCeQuadratBridgeReplayRecoveryService.Preview(i,path);
   Assert.Null(await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(i,path,metadataPatches:bridgeOnly));
   Assert.Equal(image,File.ReadAllBytes(path));
   var actual=await new DicCeQuadratBridgeReplayRecoveryService().TryRecoverAsync(i,path);
   Assert.Equal(!wrong,actual is not null);Assert.Equal(wrong?image:target,File.ReadAllBytes(path));
  }finally{Directory.Delete(dir,true);}
 }
 static SkeletonInspectionResult Inspection(string path)=>new(path,"",SkeletonImageKind.Raw2352,2352,0,64,[],"",0,0,SkeletonSourceKind.DiscImageCreator);
 static byte[] Image(int mode)
 {
  var image=new byte[64*2352];int u=mode==1?16:24;for(int n=0;n<64;n++)image[n*2352+15]=(byte)mode;
  var p=image.AsSpan(16*2352+u,2048);p[0]=1;"CD001"u8.CopyTo(p[1..]);p[6]=1;"CeQuadrat formatter"u8.CopyTo(p[446..]);BinaryPrimitives.WriteUInt32LittleEndian(p[140..],21);
  var s=image.AsSpan(17*2352+u,2048);s[0]=2;"CD001"u8.CopyTo(s[1..]);s[6]=1;"%/@"u8.CopyTo(s[88..]);Both(s[158..],22);Both(s[166..],2048);
  var t=image.AsSpan(18*2352+u,2048);t[0]=255;"CD001"u8.CopyTo(t[1..]);t[6]=1;
  var pairs=Enumerable.Range(0,260).Select(n=>((uint)(1000+n),(uint)(2000+n))).ToArray();var bridge=DicLogImportService.BuildCeQuadratJolietLinkTablePayload(pairs,2)!;
  for(int n=0;n<2;n++)bridge.AsSpan(n*2048,2048).CopyTo(image.AsSpan((19+n)*2352+u,2048));
  var d=image.AsSpan(22*2352+u,2048);Record(d,[0],2);Record(d[34..],[1],2);Record(d[68..],Encoding.BigEndianUnicode.GetBytes("AB"),0);Record(d[106..],Encoding.BigEndianUnicode.GetBytes("CD"),0);
  for(int n=0;n<64;n++)SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(n*2352,2352));return image;
 }
 static void Record(Span<byte>b,byte[] name,byte flags){b[0]=(byte)(33+name.Length+(name.Length%2==0?1:0));Both(b[2..],22);Both(b[10..],2048);b[25]=flags;b[28]=1;b[31]=1;b[32]=(byte)name.Length;name.CopyTo(b[33..]);}
 static void Both(Span<byte>b,uint v){BinaryPrimitives.WriteUInt32LittleEndian(b,v);BinaryPrimitives.WriteUInt32BigEndian(b[4..],v);}
}
