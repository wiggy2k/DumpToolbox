using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using DumpToolbox.Core;
namespace DumpToolbox.Core.Tests;
public class DicPowerIsoRecoveryTests
{
 [Theory][InlineData(1)][InlineData(2)]public void MarkerUsesLoggedApplicationAndPostTerminatorGeometry(int mode){WithImage(mode,(path,image,i)=>{var patches=DicPowerIsoRecoveryService.PreviewMarker(i,path);Assert.Single(patches);var p=patches[0];Assert.Equal(19*2352,p.Offset);int u=mode==1?16:24;Assert.Equal("POWERISO ",Encoding.ASCII.GetString(p.Replacement,u,9));Assert.All(p.Replacement.Skip(u+9).Take(2039),b=>Assert.Equal(0,b));Assert.Equal(image,File.ReadAllBytes(path));});}
 [Theory][InlineData("captured")][InlineData("live")][InlineData("nonzero")][InlineData("table")][InlineData("directory")][InlineData("application")][InlineData("svd")]
 public void ReservedMarkerCannotOverwriteCapturesFilesMetadataOrDifferentAuthoring(string condition){WithImage(1,(path,image,i)=>{if(condition=="captured")i=i with{DicExactMainInfoLbas=new HashSet<long>{19}};if(condition=="live")i=i with{Entries=[new("payload",19,2048,null,null)]};if(condition=="nonzero")image[19*2352+16+17]=1;if(condition=="table")BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(16*2352+16+140),19);if(condition=="directory")Both(image.AsSpan(17*2352+16+158),19);if(condition=="application")image.AsSpan(16*2352+16+574,128).Clear();if(condition=="svd")image.AsSpan(17*2352+16+574,128).Clear();File.WriteAllBytes(path,image);Assert.Empty(DicPowerIsoRecoveryService.PreviewMarker(i,path));Assert.Equal(image,File.ReadAllBytes(path));});}
 [Theory][InlineData(false)][InlineData(true)]public async Task CombinationRequiresEverySuppliedHash(bool wrong){string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);try{string path=Path.Combine(root,"output.bin"),targetPath=Path.Combine(root,"synthetic-target.bin");var image=Image(1);File.WriteAllBytes(path,image);var i=I(path);var marker=DicPowerIsoRecoveryService.PreviewMarker(i,path).Single();var metadata=image.AsSpan(29*2352,2352).ToArray();metadata[16+68]=65;var patches=new[]{marker,new ImageBytePatch(29*2352,image.AsSpan(29*2352,2352).ToArray(),metadata)};var target=(byte[])image.Clone();foreach(var p in patches)p.Replacement.CopyTo(target,(int)p.Offset);File.WriteAllBytes(targetPath,target);var h=await new HashCalculationService().CalculateAsync(targetPath,new());i=i with{ExpectedImageCrc32=h.Hashes["CRC32"],ExpectedImageMd5=wrong?new string('0',32):h.Hashes["MD5"],ExpectedImageSha1=h.Hashes["SHA-1"]};var baseline=await new HashCalculationService().CalculateAsync(path,new());var result=await DicPowerIsoRecoveryService.VerifyCandidateAsync(i,path,baseline,new(true,0,0,0,"synthetic metadata",[]),patches);Assert.Equal(!wrong,result is not null);Assert.Equal(wrong?image:target,File.ReadAllBytes(path));Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));}finally{Directory.Delete(root,true);}}
 [Theory][InlineData(false,false,"")][InlineData(true,false,"")][InlineData(false,true,"")]
 [InlineData(false,false,"missing")][InlineData(false,false,"unproven")]
 public async Task PublicSharedPipelineUsesOrdinarySourceNamesAndPreservesRawCapture(bool wrongStrongHash,bool alreadyUnversioned,string obstacle)
 {
  string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  try{
   string path=Path.Combine(root,"output.bin"),expected=Path.Combine(root,"expected.bin"),sources=Path.Combine(root,"sources");Directory.CreateDirectory(sources);
   string source=Path.Combine(sources,"File.txt");File.WriteAllBytes(source,[1,2,3,4]);var image=IntegrationImage();
   image[60*2352+14]^=1; // unrelated exact raw capture must survive candidate materialization
   File.WriteAllBytes(path,image);
   var entry=new SkeletonContentEntry("/FILE.TXT",30,4,null,null,RequiresSource:true,RecordingTime:new DateTimeOffset(2010,1,1,0,0,0,TimeSpan.Zero));
   string volDesc=Path.Combine(root,"disc_volDesc.txt");File.WriteAllText(volDesc,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 64\n");
   var i=I(path)with{HashPath=volDesc,Entries=[entry],DicExactRawSectorOverrides=new Dictionary<long,byte[]>{{60,image.AsSpan(60*2352,2352).ToArray()}}};
   var matches=new Dictionary<string,SkeletonSourceMatch>{{entry.Path,new(entry,source,"",false,"Joliet path -> DIC primary ISO9660 record + exact size","File.txt")}};
   var current=new DicJolietNameUpdateResult(true,1,0,1,"ordinary sources",[]){RecordOrdering=Mastering.JolietRecordOrdering.CaseSensitiveUcs2Identifier,PathTableOrdering=Mastering.JolietPathTableOrdering.CaseSensitiveUcs2Identifier};
   var preview=await new DicLogImportService().PreviewMatchedJolietVariationAsync(i,matches,sources,false,
    new(current.RecordOrdering.Value,current.PathTableOrdering.Value,false,Mastering.JolietNameShortening.Preserve,false));
   Assert.True(preview.Update.Updated);Assert.NotEmpty(preview.Patches);
   if(alreadyUnversioned){foreach(var patch in preview.Patches)patch.Replacement.CopyTo(image,(int)patch.Offset);File.WriteAllBytes(path,image);
    preview=await new DicLogImportService().PreviewMatchedJolietVariationAsync(i,matches,sources,false,new(current.RecordOrdering.Value,current.PathTableOrdering.Value,false,Mastering.JolietNameShortening.Preserve,false));
    Assert.True(preview.Update.Updated);Assert.Empty(preview.Patches);}
   var target=(byte[])image.Clone();foreach(var patch in preview.Patches)patch.Replacement.CopyTo(target,(int)patch.Offset);
   "POWERISO "u8.CopyTo(target.AsSpan(19*2352+16));SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(19*2352,2352));
   int record=29*2352+16+68;Assert.Equal("File.txt",Encoding.BigEndianUnicode.GetString(target,record+33,target[record+32]));
   File.WriteAllBytes(expected,target);var wanted=await new HashCalculationService().CalculateAsync(expected,new());
   i=i with{ExpectedImageCrc32=wanted.Hashes["CRC32"],ExpectedImageMd5=wrongStrongHash?new string('0',32):wanted.Hashes["MD5"],ExpectedImageSha1=wanted.Hashes["SHA-1"]};
   var baseline=await new HashCalculationService().CalculateAsync(path,new());
   if(obstacle=="missing")matches.Clear();
   if(obstacle=="unproven")matches[entry.Path]=matches[entry.Path]with{MatchMethod="Unproven source"};
   bool? result=obstacle.Length==0?await new DicRebuildRecoveryService().TryRecoverAsync(i,new(path,1,0,image.Length),matches,sources,current,false,baseline,
    referenceVerifiedIsoMetadataMatches:alreadyUnversioned):
    await new DicPowerIsoRecoveryService().TryRecoverAsync(i,path,matches,sources,current,baseline)is not null;
   bool accept=!wrongStrongHash&&obstacle.Length==0;Assert.Equal(accept,result);Assert.Equal(accept?target:image,File.ReadAllBytes(path));
   Assert.Equal(image.AsSpan(60*2352,2352).ToArray(),File.ReadAllBytes(path).AsSpan(60*2352,2352).ToArray());
   Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));
  }finally{Directory.Delete(root,true);}
 }
 static byte[] IntegrationImage()
 {
  var image=Image(1);var payloads=Enumerable.Range(0,64).Select(n=>image.AsSpan(n*2352+16,2048).ToArray()).ToArray();
  Both(payloads[16].AsSpan(80),64);Both(payloads[17].AsSpan(80),64);
  Record(payloads[16].AsSpan(156),28,2048,2,[0]);Record(payloads[17].AsSpan(156),29,2048,2,[0]);
  foreach(int lba in new[]{20,22,24,26}){var p=payloads[lba];p[0]=1;uint extent=lba<24?28u:29u;if(lba%4==0){BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(2),extent);p[6]=1;}else{BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(2),extent);p[7]=1;}}
  foreach(int lba in new[]{28,29}){var p=payloads[lba];int n=Record(p,(uint)lba,2048,2,[0]);n+=Record(p.AsSpan(n),(uint)lba,2048,2,[1]);Record(p.AsSpan(n),30,4,0,lba==28?Encoding.ASCII.GetBytes("FILE.TXT"):Encoding.BigEndianUnicode.GetBytes("File.txt;1"));}
  new byte[]{1,2,3,4}.CopyTo(payloads[30],0);for(int n=0;n<64;n++)SkeletonResurrectionService.BuildMode1Sector(n,payloads[n],image.AsSpan(n*2352,2352));return image;
 }
 static int Record(Span<byte> bytes,uint lba,uint size,byte flags,byte[] name){int length=33+name.Length+(name.Length%2==0?1:0);bytes=bytes[..length];bytes.Clear();bytes[0]=(byte)length;Both(bytes[2..],lba);Both(bytes[10..],size);bytes[18]=110;bytes[19]=1;bytes[20]=1;bytes[25]=flags;bytes[28]=1;bytes[31]=1;bytes[32]=(byte)name.Length;name.CopyTo(bytes[33..]);return length;}
 static void WithImage(int mode,Action<string,byte[],SkeletonInspectionResult> test){string path=Path.GetTempFileName();try{var image=Image(mode);File.WriteAllBytes(path,image);test(path,image,I(path));}finally{File.Delete(path);}}
 static SkeletonInspectionResult I(string p)=>new(p,"",SkeletonImageKind.Raw2352,2352,0,64,[],"",0,0,SkeletonSourceKind.DiscImageCreator);
 static byte[] Image(int mode){var image=new byte[64*2352];int u=mode==1?16:24;for(int n=0;n<64;n++)image[n*2352+15]=(byte)mode;for(int v=0;v<3;v++){var p=image.AsSpan((16+v)*2352+u,2048);p[0]=(byte)(v==2?255:v+1);"CD001"u8.CopyTo(p[1..]);p[6]=1;if(v==2)continue;(v==0?Encoding.ASCII:Encoding.BigEndianUnicode).GetBytes("PowerISO").CopyTo(p[574..]);Both(p[132..],10);BinaryPrimitives.WriteUInt32LittleEndian(p[140..],(uint)(v==0?20:24));BinaryPrimitives.WriteUInt32BigEndian(p[148..],(uint)(v==0?22:26));Both(p[158..],(uint)(28+v));Both(p[166..],2048);if(v==1)"%/E"u8.CopyTo(p[88..]);}return image;}
 static void Both(Span<byte>b,uint value){BinaryPrimitives.WriteUInt32LittleEndian(b,value);BinaryPrimitives.WriteUInt32BigEndian(b[4..],value);}
}

