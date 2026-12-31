namespace DumpToolbox.Core.Tests;

public sealed class DicJolietVersionSuffixRecoveryTests
{
    [Theory]
    [InlineData(2048,25,true)]
    [InlineData(4096,26,true)]
    [InlineData(2048,26,false)]
    [InlineData(4096,25,false)]
    public void PrimaryOrderCandidateRequiresNativePairedRootGeometry(int primaryBytes,int supplementary,bool expected)
    {
        string folder=Path.Combine(Path.GetTempPath(),"joliet-paired-roots-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try
        {
            string path=Path.Combine(folder,"native.iso");var bytes=new byte[48*2048];
            for(int n=0;n<3;n++){int p=(16+n)*2048;bytes[p]=(byte)(n==0?1:n==1?2:255);"CD001"u8.CopyTo(bytes.AsSpan(p+1));bytes[p+6]=1;}
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16*2048+158),24);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16*2048+166),(uint)primaryBytes);
            "%/@"u8.CopyTo(bytes.AsSpan(17*2048+88));System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(17*2048+158),(uint)supplementary);
            File.WriteAllBytes(path,bytes);
            var inspection=new SkeletonInspectionResult(path,"",SkeletonImageKind.Cooked2048,2048,0,48,[],"TEST",0,0,SkeletonSourceKind.DiscImageCreator);
            Assert.Equal(expected,DicJolietVersionSuffixRecoveryService.HasLoggedPairedRoots(inspection,CancellationToken.None));
        }
        finally{Directory.Delete(folder,true);}
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task CandidateCommitRequiresBothSuppliedStrongHashesEvenWhenCrcMatches(bool md5Matches, bool sha1Matches)
    {
        string folder=Path.Combine(Path.GetTempPath(),"joliet-version-hashes-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path=Path.Combine(folder,"baseline.iso"), target=Path.Combine(folder,"target.iso");
            var original=new byte[4096];var changed=(byte[])original.Clone();changed[100]=59;
            await File.WriteAllBytesAsync(path,original);await File.WriteAllBytesAsync(target,changed);
            var hasher=new HashCalculationService();var baseline=await hasher.CalculateAsync(path,new());
            var expected=await hasher.CalculateAsync(target,new());
            var inspection=new SkeletonInspectionResult(path,"",SkeletonImageKind.Cooked2048,2048,0,2,[],"TEST",0,0,SkeletonSourceKind.DiscImageCreator)
            {
                ExpectedImageCrc32=expected.Hashes["CRC32"],
                ExpectedImageMd5=md5Matches?expected.Hashes["MD5"]:new string('0',32),
                ExpectedImageSha1=sha1Matches?expected.Hashes["SHA-1"]:new string('0',40)
            };
            var update=new DicJolietNameUpdateResult(true,1,0,1,"test",[]);
            var result=await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection,path,baseline,update,
                [new ImageBytePatch(100,[0],[59])]);
            Assert.Equal(md5Matches&&sha1Matches,result is not null);
            Assert.Equal(md5Matches&&sha1Matches?changed:original,await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.GetFiles(folder,"*.poweriso-candidate"));
        }
        finally {Directory.Delete(folder,true);}
    }
}
