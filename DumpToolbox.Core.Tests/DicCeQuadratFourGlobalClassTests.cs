using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace DumpToolbox.Core.Tests;

public sealed class DicCeQuadratFourGlobalClassTests
{
 [Theory]
 [InlineData(1,0)][InlineData(1,1)][InlineData(1,2)][InlineData(1,3)]
 [InlineData(2,0)][InlineData(2,1)][InlineData(2,2)][InlineData(2,3)]
 public async Task CompleteStartupClassesCombineWithDeterministicFooter(int mode,int footer)
  =>await Check(mode,footer,"none",true);
 [Theory]
 [InlineData("fifth-zero-class")][InlineData("captured-child")][InlineData("live-child")]
 [InlineData("nonzero-startup")][InlineData("late-overwritten-class")]
 [InlineData("bad-md5")][InlineData("bad-sha1")][InlineData("no-strong")]
 [InlineData("wrong-author")][InlineData("malformed-xa")]
 public async Task InvalidModelOrAnyWrongTargetHashPreservesBaseline(string obstacle)
  =>await Check(obstacle=="malformed-xa"?2:1,0,obstacle,false);
 [Fact]
 public async Task ExistingThreeClassRecoveryStillWorks()=>await Check(1,0,"three-classes",true);
 static async Task Check(int mode,int footer,string obstacle,bool accept)
 {
  string root=NewRoot();try{
   byte[] image=Image(mode,obstacle,out var slots),target=Expected(image,mode,slots,footer,obstacle);
   string path=Path.Combine(root,"baseline.bin");File.WriteAllBytes(path,image);
   var i=Inspect(path,target);
   if(obstacle=="bad-md5")i=i with{ExpectedImageMd5=new string('0',32)};
   if(obstacle=="bad-sha1")i=i with{ExpectedImageSha1=new string('0',40)};
   if(obstacle=="no-strong")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};
   if(obstacle=="captured-child")i=i with{DicExactMainInfoLbas=new HashSet<long>{21}};
   if(obstacle=="live-child")i=i with{Entries=[new("ordinary",21,2048,null,null)]};
   var result=await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(i,path,metadataPatches:Layouts(image,mode)[footer]);
   Assert.Equal(accept,result is not null);Assert.Equal(accept?target:image,File.ReadAllBytes(path));
   Assert.Empty(Directory.GetFiles(root,"*.cequadrat-padding-candidate"));
  }finally{Directory.Delete(root,true);}
 }
 static string NewRoot(){string p=Path.Combine(Path.GetTempPath(),"ceq-four-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p;}
 static SkeletonInspectionResult Inspect(string path,byte[] target)=>new(path,"",SkeletonImageKind.Raw2352,2352,0,64,[],"",0,0,SkeletonSourceKind.DiscImageCreator,Crc32.Compute(target).ToString("x8"),Convert.ToHexString(MD5.HashData(target)),Convert.ToHexString(SHA1.HashData(target)));
 static byte[] Image(int mode,string obstacle,out List<(int Lba,int Offset,int Class)> slots)
 {
  byte[] image=new byte[64*2352];slots=[];int u=mode==1?16:24;
  for(int n=0;n<64;n++){if(mode==1)SkeletonResurrectionService.BuildMode1Sector(n,new byte[2048],image.AsSpan(n*2352,2352));else SkeletonResurrectionService.BuildMode2Form1Sector(n,new byte[2048],0,0,8,0,image.AsSpan(n*2352,2352));}
  var pvd=image.AsSpan(16*2352+u,2048);pvd[0]=1;"CD001"u8.CopyTo(pvd[1..]);pvd[6]=1;Both(pvd[80..],64);if(obstacle!="wrong-author")"CeQuadrat ISO formatter"u8.CopyTo(pvd[446..]);
  var svd=image.AsSpan(17*2352+u,2048);svd[0]=2;"CD001"u8.CopyTo(svd[1..]);svd[6]=1;"%/@"u8.CopyTo(svd[88..]);Both(svd[158..],20);Both(svd[166..],2048);
  image[18*2352+u]=255;"CD001"u8.CopyTo(image.AsSpan(18*2352+u+1));
  int pos=0;pos+=Record(image.AsSpan(20*2352+u+pos),[0],20,2048,true);pos+=Record(image.AsSpan(20*2352+u+pos),[1],20,2048,true);
  int classIndex=0;
  foreach(int length in new[]{6,8,10,10}){byte[] name=Encoding.BigEndianUnicode.GetBytes(new string((char)('A'+classIndex),length/2));slots.Add((20,pos+33+length,classIndex));pos+=Record(image.AsSpan(20*2352+u+pos),name,40,4,false);if(length!=10||classIndex<2)classIndex++;}
  pos+=Record(image.AsSpan(20*2352+u+pos),Encoding.BigEndianUnicode.GetBytes("zz"),21,2048,true);
  pos=0;pos+=Record(image.AsSpan(21*2352+u+pos),[0],21,2048,true);pos+=Record(image.AsSpan(21*2352+u+pos),[1],20,2048,true);
  if(obstacle!="three-classes"){slots.Add((21,pos+45,3));pos+=Record(image.AsSpan(21*2352+u+pos),Encoding.BigEndianUnicode.GetBytes("AAAAAA"),40,4,false);}
  if(obstacle=="fifth-zero-class"){pos+=Record(image.AsSpan(21*2352+u+pos),Encoding.BigEndianUnicode.GetBytes("BBBBBBB"),40,4,false);}
  if(obstacle=="late-overwritten-class"){slots.Add((21,pos+39,4));pos+=Record(image.AsSpan(21*2352+u+pos),Encoding.BigEndianUnicode.GetBytes("CCC"),40,4,false);}
  if(obstacle=="nonzero-startup")image[20*2352+u+slots[0].Offset]=7;
  foreach(int lba in new[]{16,17,18,20,21})SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(lba*2352,2352));
  if(obstacle=="malformed-xa")image[20*2352+20]^=1;
  return image;
 }
 static byte[] Expected(byte[] image,int mode,List<(int Lba,int Offset,int Class)> slots,int footer,string obstacle)
 {
  byte[] target=(byte[])image.Clone();byte[] values=[0x23,0x67,0xa5,0xe1,0x57];int u=mode==1?16:24;
  foreach(var s in slots)target[s.Lba*2352+u+s.Offset]=values[s.Class];foreach(int lba in new[]{20,21})SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(lba*2352,2352));
  foreach(var p in Layouts(image,mode)[footer])p.Replacement.CopyTo(target,p.Offset);return target;
 }
 static IReadOnlyList<IReadOnlyList<ImageBytePatch>> Layouts(byte[] image,int mode)
 {
  ImageBytePatch Patch(int lba,byte[] payload){var before=image.AsSpan(lba*2352,2352).ToArray();var after=(byte[])before.Clone();payload.CopyTo(after,mode==1?16:24);SkeletonResurrectionService.RebuildForm1ProtectionFields(after);return new(lba*2352,before,after);}
  return [[],[Patch(63,CeQuadratFooterCodec.BuildTextPayload(63))],[Patch(62,CeQuadratFooterCodec.BuildTextPayload(62)),Patch(63,CeQuadratFooterCodec.BuildBinaryPayload(63,CeQuadratBinaryFooterVariant.Basic))],[Patch(62,CeQuadratFooterCodec.BuildTextPayload(62)),Patch(63,CeQuadratFooterCodec.BuildBinaryPayload(63,CeQuadratBinaryFooterVariant.Extended))]];
 }
 static int Record(Span<byte> b,byte[] id,uint lba,uint size,bool directory){int len=33+id.Length+(id.Length%2==0?1:0);b[..len].Clear();b[0]=(byte)len;Both(b[2..],lba);Both(b[10..],size);b[25]=directory?(byte)2:(byte)0;b[28]=b[31]=1;b[32]=(byte)id.Length;id.CopyTo(b[33..]);return len;}
 static void Both(Span<byte> b,uint value){BinaryPrimitives.WriteUInt32LittleEndian(b,value);BinaryPrimitives.WriteUInt32BigEndian(b[4..],value);}
}

