using System.Security.Cryptography;
using System.Text;
namespace DumpToolbox.Core.Tests;
public sealed class DicBlockIndicatorRecoveryTests
{
 [Theory]
 [InlineData(false,false,false,false)]
 [InlineData(true,false,false,false)]
 [InlineData(false,true,false,false)]
 [InlineData(false,false,true,false)]
 [InlineData(false,false,false,true)]
 public async Task LoggedFillBodyAndUnknownHeaderCombineWithModeBits(bool fillAlreadyPresent,bool mode2Header,bool wrongHash,bool loggedZero)
 {
  string path=Path.GetTempFileName();
  try
  {
   byte[] baseline=Build(false),expected=(byte[])baseline.Clone();
   expected[15]=0xe1;SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(0,2352));
   expected.AsSpan(2*2352+16,2336).Fill(0x55);expected[2*2352+15]=(byte)(mode2Header?2:1);
   baseline.AsSpan(2*2352,2352).Clear();if(fillAlreadyPresent)baseline.AsSpan(2*2352+16,2336).Fill(0x55);
   File.WriteAllBytes(path,baseline);
   var inspection=new SkeletonInspectionResult(path,"",SkeletonImageKind.Raw2352,2352,0,3,[],"",0,0,SkeletonSourceKind.DiscImageCreator)
   {
    DicBlockIndicatorLbas=new HashSet<long>{0},DicLoggedFill55ExceptHeaderLbas=new HashSet<long>{2},
    DicRawHeaderOverrides=new Dictionary<long,byte[]>{{0,[0,2,0]},{2,[0,2,2]}},
    DicExactZeroSectorLbas=loggedZero?new HashSet<long>{2}:null,
    ExpectedImageCrc32=Crc32.Compute(expected).ToString("x8"),ExpectedImageMd5=wrongHash?new string('0',32):Convert.ToHexString(MD5.HashData(expected)),ExpectedImageSha1=Convert.ToHexString(SHA1.HashData(expected))
   };
   var result=await new DicRawErrorRecoveryService().TryRecoverAsync(inspection,path);
   bool pass=!wrongHash&&!loggedZero;Assert.Equal(pass,result is not null);Assert.Equal(pass?expected:baseline,File.ReadAllBytes(path));
  }
  finally{File.Delete(path);}
 }

 [Theory]
 [InlineData(false,false,false,false)]
 [InlineData(true,false,false,false)]
 [InlineData(false,true,false,false)]
 [InlineData(false,true,true,false)]
 [InlineData(false,false,false,true)]
 public async Task IndependentModeBitsCombineWithCapturesAndRequireAllHashes(bool mode2,bool capture,bool wrongHash,bool missingPayload)
 {
  string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  try
  {
   string image=Path.Combine(root,"rebuilt.bin"),log=Path.Combine(root,"disc_mainError.txt");
   var original=Build(mode2);var expected=(byte[])original.Clone();
   expected[15]|=0xe0;expected[2352+15]|=0x40;
   if(!mode2){SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(0,2352));SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(2352,2352));}
   if(capture||missingPayload){expected[2*2352+100]^=37;SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(2*2352,2352));}
   if(capture)
   {
    var text=new StringBuilder("LBA[2, test]: Skip descrambling\n========== LBA[2, test] Main Channel ==========\n");
    for(int p=0;p<2352;p+=16)text.AppendLine($"{p:X4}: {string.Join(" ",expected.Skip(2*2352+p).Take(Math.Min(16,2352-p)).Select(b=>b.ToString("X2")))} ");
    File.WriteAllText(log,text.ToString());
   }
   File.WriteAllBytes(image,original);
   var inspection=new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,3,[],"",0,0,SkeletonSourceKind.DiscImageCreator)
   {
    DicBlockIndicatorLbas=new HashSet<long>{0,1},CompanionPaths=capture?[log]:[],
    // The real log stores only three address bytes when the Mode byte is unknown.
    DicRawHeaderOverrides=new Dictionary<long,byte[]>{{0,[0,2,0]},{1,[0,2,1]}},
    ExpectedImageCrc32=Crc32.Compute(expected).ToString("x8"),ExpectedImageMd5=wrongHash?new string('0',32):Convert.ToHexString(MD5.HashData(expected)),ExpectedImageSha1=Convert.ToHexString(SHA1.HashData(expected))
   };
   var result=await new DicRawErrorRecoveryService().TryRecoverAsync(inspection,image);
   bool pass=!wrongHash&&!missingPayload;Assert.Equal(pass,result is not null);Assert.Equal(pass?expected:original,File.ReadAllBytes(image));
   Assert.Empty(Directory.GetFiles(root,"*.raw-error-candidate"));
  }
  finally{Directory.Delete(root,true);}
 }
 private static byte[] Build(bool mode2)
 {
  var bytes=new byte[3*2352];for(int l=0;l<3;l++){var p=new byte[2048];new Random(912+l).NextBytes(p);if(mode2)SkeletonResurrectionService.BuildMode2Form1Sector(l,p,0,0,8,0,bytes.AsSpan(l*2352,2352));else SkeletonResurrectionService.BuildMode1Sector(l,p,bytes.AsSpan(l*2352,2352));}return bytes;
 }
}
