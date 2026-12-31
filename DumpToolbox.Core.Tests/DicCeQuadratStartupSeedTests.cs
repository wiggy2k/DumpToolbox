using System.Buffers.Binary;
using System.Text;
namespace DumpToolbox.Core.Tests;
public sealed class DicCeQuadratStartupSeedTests
{
 [Theory][InlineData(1,false,false)][InlineData(2,false,false)][InlineData(1,true,false)][InlineData(2,true,false)][InlineData(1,true,true)]
 public async Task KnownRootStartupSeedsCombineWithAtMostThreeUnknownClasses(int mode,bool continuation,bool twoSeeds)
  =>await Check(mode,continuation,twoSeeds,"none",true);
 [Fact]
 public async Task CompleteFourClassContinuationDoesNotRequireAnObservedSeed()
  =>await Check(1,true,false,"four arbitrary classes",true);
 [Theory][InlineData("wrong strong hash")][InlineData("captured continuation")][InlineData("occupied continuation")][InlineData("other authoring")]
 public async Task UnsupportedOrConflictingEvidenceLeavesTheBaselineUnchanged(string obstacle)
  =>await Check(1,true,false,obstacle,false);
 static async Task Check(int mode,bool continuation,bool twoSeeds,string obstacle,bool accept)
 {
  string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  try{
   int u=mode==1?16:24;byte[] image=Image(mode,continuation,twoSeeds,out var slots),target=(byte[])image.Clone();
   byte[] values=twoSeeds?[0x52,0x4f,0x14,0xbf,1]:[0x52,0x4f,0x82,continuation?(byte)1:(byte)0xbf];
   if(obstacle=="four arbitrary classes")values[^1]=0xa7;
   for(int n=0;n<slots.Count;n++)target[slots[n]]=values[n];
   foreach(int lba in new[]{20,21})SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(lba*2352,2352));
   if(obstacle=="other authoring"){image.AsSpan(16*2352+u+446,128).Clear();target.AsSpan(16*2352+u+446,128).Clear();foreach(var body in new[]{image,target})SkeletonResurrectionService.RebuildForm1ProtectionFields(body.AsSpan(16*2352,2352));}
   string path=Path.Combine(root,"baseline.bin"),expected=Path.Combine(root,"target.bin");File.WriteAllBytes(path,image);File.WriteAllBytes(expected,target);
   var h=await new HashCalculationService().CalculateAsync(expected,new());
   var i=new SkeletonInspectionResult(path,"",SkeletonImageKind.Raw2352,2352,0,64,[],"",0,0,SkeletonSourceKind.DiscImageCreator,
    h.Hashes["CRC32"],obstacle=="wrong strong hash"?new string('0',32):h.Hashes["MD5"],h.Hashes["SHA-1"])
    with{DicExactMainInfoLbas=obstacle=="captured continuation"?new HashSet<long>{21}:null,
     Entries=obstacle=="occupied continuation"?[new("payload",21,2048,null,null)]:[]};
   var recovered=await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(i,path);
   Assert.Equal(accept,recovered is not null);Assert.Equal(accept?target:image,File.ReadAllBytes(path));
   Assert.Empty(Directory.GetFiles(root,"*.cequadrat-padding-candidate"));
  }finally{Directory.Delete(root,true);}
 }
 static byte[] Image(int mode,bool continuation,bool twoSeeds,out List<int> slots)
 {
  var result=new byte[64*2352];int u=mode==1?16:24;slots=[];
  for(int n=0;n<64;n++)result[n*2352+15]=(byte)mode;
  var pvd=result.AsSpan(16*2352+u,2048);pvd[0]=1;"CD001"u8.CopyTo(pvd[1..]);pvd[6]=1;"CeQuadrat ISO formatter"u8.CopyTo(pvd[446..]);
  var svd=result.AsSpan(17*2352+u,2048);svd[0]=2;"CD001"u8.CopyTo(svd[1..]);svd[6]=1;"%/@"u8.CopyTo(svd[88..]);Both(svd[158..],20);Both(svd[166..],continuation?4096u:2048u);
  var body=result.AsSpan(20*2352+u,2048);int pos=Record(body,[0],continuation?4096u:2048u);pos+=Record(body[pos..],[1],continuation?4096u:2048u);
  int classes=twoSeeds?5:4;for(int n=0;n<classes;n++){
   int lba=20;if(continuation&&n==classes-1){lba=21;pos=0;}
   byte[] name=Encoding.BigEndianUnicode.GetBytes(new string((char)('A'+n),3+n));slots.Add(lba*2352+u+pos+33+name.Length);
   pos+=Record(result.AsSpan(lba*2352+u+pos),name,4);
  }
  for(int n=0;n<64;n++)SkeletonResurrectionService.RebuildForm1ProtectionFields(result.AsSpan(n*2352,2352));return result;
 }
 static int Record(Span<byte> destination,byte[] name,uint size){int length=33+name.Length+(name.Length%2==0?1:0);var r=destination[..length];r.Clear();r[0]=(byte)length;Both(r[2..],name.Length==1?20u:40u);Both(r[10..],size);r[25]=name.Length==1?(byte)2:(byte)0;r[28]=1;r[31]=1;r[32]=(byte)name.Length;name.CopyTo(r[33..]);return length;}
 static void Both(Span<byte> b,uint value){BinaryPrimitives.WriteUInt32LittleEndian(b,value);BinaryPrimitives.WriteUInt32BigEndian(b[4..],value);}
}
