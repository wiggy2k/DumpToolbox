using System.Text;
namespace DumpToolbox.Core.Tests;
[Collection("Default rule files")]
public sealed class DicRawEofCombinationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiresJointRawAndEofRepairAndEveryStrongHash(bool wrongHash)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var image=new byte[83*2352];for(int l=0;l<83;l++)SkeletonResurrectionService.BuildMode1Sector(l,new byte[2048],image.AsSpan(l*2352,2352));
            var pvd=new byte[2048];pvd[0]=1;"CD001"u8.CopyTo(pvd.AsSpan(1));pvd[6]=1;
            Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd,8);Encoding.ASCII.GetBytes("EASY CD CREATOR 4.2 (292)").CopyTo(pvd,574);
            SkeletonResurrectionService.BuildMode1Sector(16,pvd,image.AsSpan(16*2352,2352));
            var donor=new byte[2048];new Random(982).NextBytes(donor);SkeletonResurrectionService.BuildMode1Sector(56,donor,image.AsSpan(56*2352,2352));
            var target=(byte[])image.Clone();var tail=new byte[2048];donor.AsSpan(64).CopyTo(tail.AsSpan(64));SkeletonResurrectionService.BuildMode1Sector(80,tail,target.AsSpan(80*2352,2352));
            var frame=target.AsSpan(31*2352,2352).ToArray();frame[15]=0xe1;SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);frame.CopyTo(target,31*2352);
            string baseline=Path.Combine(root,"baseline.bin"),expected=Path.Combine(root,"target.bin");File.WriteAllBytes(baseline,image);File.WriteAllBytes(expected,target);
            var hashes=await new HashCalculationService().CalculateAsync(expected,new());
            var inspection=new SkeletonInspectionResult(baseline,"",SkeletonImageKind.Raw2352,2352,0,83,[new("/partial",80,64,null,null)],"",1,0,SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"],wrongHash?new string('0',32):hashes.Hashes["MD5"],hashes.Hashes["SHA-1"]){DicBlockIndicatorLbas=new HashSet<long>{31}};
            var result=await new DicRawErrorRecoveryService().TryRecoverAsync(inspection,baseline,matches:new Dictionary<string,SkeletonSourceMatch>());
            Assert.Equal(!wrongHash,result is not null);Assert.Equal(wrongHash?image:target,File.ReadAllBytes(baseline));
        }
        finally{Directory.Delete(root,true);}
    }
}
