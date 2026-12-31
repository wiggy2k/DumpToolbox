using System.Security.Cryptography;
namespace DumpToolbox.Core.Tests;
public sealed class Mode1ReservedTests
{
 [Fact]
 public void ParserRequiresEveryByteOnce()
 {
  string line=string.Join(", ",Enumerable.Range(0,8).Select(i=>$"[0x{2068+i:x}]:0x{i+1:x2}"));
  Assert.Equal(new byte[]{1,2,3,4,5,6,7,8},DicLogImportService.ParseMode1ReservedBytes(line));
  Assert.Null(DicLogImportService.ParseMode1ReservedBytes(line[..line.LastIndexOf(',')]));
  Assert.Null(DicLogImportService.ParseMode1ReservedBytes(line+", [0x814]:0x01"));
 }
 [Fact]
 public void LoggedReservedRecipePreservesPayloadAndStrongerRawCapture()
 {
  byte[] payload=new byte[2048];new Random(12).NextBytes(payload);byte[] frame=new byte[2352];SkeletonResurrectionService.BuildMode1Sector(3,payload,frame);
  byte[] edc=frame.AsSpan(2064,4).ToArray(),reserved=[1,2,3,4,5,6,7,8];
  var i=new SkeletonInspectionResult("","",SkeletonImageKind.Raw2352,2352,0,4,[],"",0,0,SkeletonSourceKind.DiscImageCreator)
   {DicMode1ReservedOverrides=new Dictionary<long,byte[]>{{3,reserved}}};
  SkeletonResurrectionService.ApplyDicFinalSectorRecipes(i,3,frame);
  Assert.Equal(payload,frame.AsSpan(16,2048).ToArray());Assert.Equal(edc,frame.AsSpan(2064,4).ToArray());Assert.Equal(reserved,frame.AsSpan(2068,8).ToArray());
  byte[] exact=(byte[])frame.Clone();exact[2068]=99;
  SkeletonResurrectionService.ApplyDicFinalSectorRecipes(i with{DicExactRawSectorOverrides=new Dictionary<long,byte[]>{{3,exact}}},3,frame);Assert.Equal(exact,frame);
 }
 [Fact]
 public async Task ImportPreservesCompletePerSectorReservedEvidence()
 {
  string dir=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
  try
  {
   byte[] pvd=new byte[2048];pvd[0]=1;"CD001"u8.CopyTo(pvd.AsSpan(1));pvd[6]=1;
   void Both(int offset,uint value){System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(offset),value);System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(offset+4),value);}
   pvd[129]=8;pvd[130]=8;Both(80,40);Both(132,10);Both(158,19);Both(166,2048);pvd[156]=34;pvd[181]=2;pvd[184]=1;pvd[187]=1;pvd[188]=1;pvd[140]=20;pvd[151]=21;
   var main=new System.Text.StringBuilder("========== LBA[000016, 0x10]: Main Channel ==========\n");for(int p=0;p<2048;p+=16)main.AppendLine($"{p:X4}: {string.Join(' ',pvd.Skip(p).Take(16).Select(b=>b.ToString("X2")))}");File.WriteAllText(Path.Combine(dir,"disc_mainInfo.txt"),main.ToString());
   byte[] directory=new byte[2048];
   void Record(int at,uint extent,uint length,byte flags,byte[] id){int size=33+id.Length+(id.Length%2==0?1:0);directory[at]=(byte)size;System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(at+2),extent);System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(directory.AsSpan(at+6),extent);System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(at+10),length);System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(directory.AsSpan(at+14),length);directory[at+18]=120;directory[at+19]=1;directory[at+20]=1;directory[at+25]=flags;directory[at+28]=1;directory[at+31]=1;directory[at+32]=(byte)id.Length;id.CopyTo(directory,at+33);}
   Record(0,19,2048,2,[0]);Record(34,19,2048,2,[1]);Record(68,30,2048,0,"FILE.BIN;1"u8.ToArray());
   var dirDump=new System.Text.StringBuilder("========== LBA[000019, 0x13]: Main Channel ==========\n");for(int pos=0;pos<2048;pos+=16)dirDump.AppendLine($"{pos:X4}: {string.Join(' ',directory.Skip(pos).Take(16).Select(b=>b.ToString("X2")))}");File.AppendAllText(Path.Combine(dir,"disc_mainInfo.txt"),dirDump.ToString());
   string fields=string.Join(", ",Enumerable.Range(0,8).Select(i=>$"[0x{2068+i:x}]:0x{i+1:x2}"));
   File.WriteAllLines(Path.Combine(dir,"disc_EccEdc.txt"),Enumerable.Range(0,40).Select(l=>$"LBA[{l:D6}, 0x{l:x}], MSF[00:02:{l:D2}], mode 1"+(l is 0 or 32?" Reserved doesn't zero. "+fields:"")));
   File.WriteAllText(Path.Combine(dir,"disc_volDesc.txt"),
    "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 40\nPath Table Size: 10\nLocation of Occurrence of Path Table: 20\n"+
    "Length of Directory Record: 34\nLocation of Extent: 19\nData Length: 2048\nFile Flags: 2\nFile Identifier: \0\n"+
    "========== LBA[000020, 0x00014]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 19\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n"+
    "========== LBA[000019, 0x00013]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: 30\nData Length: 2048\nFile Flags: 0\nFullPath: /FILE.BIN\nFile Identifier: FILE.BIN;1\n");
   var result=await new DicLogImportService().ImportAsync(Path.Combine(dir,"disc_volDesc.txt"));Assert.Equal(2,result.Inspection.DicMode1ReservedOverrides.Count);
   using var file=File.OpenRead(result.Inspection.SkeletonPath);byte[] reserved=new byte[8];foreach(int l in new[]{0,32}){file.Position=l*2352L+2068;file.ReadExactly(reserved);Assert.Equal(new byte[]{1,2,3,4,5,6,7,8},reserved);}
  }
  finally{Directory.Delete(dir,true);}
 }
 [Theory]
 [InlineData(0,0,false)] [InlineData(98,0,false)] [InlineData(0,2,false)] [InlineData(-1,0,false)] [InlineData(0,2,true)]
 public async Task IsoTargetTrialsRequireEveryHash(int phase,int tail,bool wrong)
 {
  string dir=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
  try{
   const int count=241;byte[] iso=new byte[count*2048];new Random(37).NextBytes(iso);
   byte[] standard=new byte[count*2352],expected=new byte[standard.Length],mask=new byte[2352];CdPregapScrambleService.ScrambleSectorInPlace(mask);
   Assert.Equal("486436AB56FF7EC0",Convert.ToHexString(mask.AsSpan(2068,8)));
   for(int l=0;l<count;l++){SkeletonResurrectionService.BuildMode1Sector(l,iso.AsSpan(l*2048,2048),standard.AsSpan(l*2352,2352));standard.AsSpan(l*2352,2352).CopyTo(expected.AsSpan(l*2352));if(l<count-tail&&(phase<0||(l+phase)%196<98))SkeletonResurrectionService.ApplyMode1ReservedBytes(expected.AsSpan(l*2352,2352),mask.AsSpan(2068,8));}
   var target=new HashTarget(expected.Length,Crc32.Compute(expected),wrong?new string('0',32):Convert.ToHexString(MD5.HashData(expected)),Sha1:Convert.ToHexString(SHA1.HashData(expected)));
   string input=Path.Combine(dir,"input.iso"),output=Path.Combine(dir,"output.bin");File.WriteAllBytes(input,iso);
   await new Iso2BinService().ConvertAsync(input,output,Iso2BinModeSelection.Mode1,target:target);
   Assert.Equal(wrong?standard:expected,File.ReadAllBytes(output));Assert.Equal(iso,File.ReadAllBytes(input));Assert.Empty(Directory.GetFiles(dir,"*.mode1-reserved"));
  }finally{Directory.Delete(dir,true);}
 }
}
