using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicPreFilePaddingTests
{
    [Theory]
    [InlineData("match")]
    [InlineData("between files")]
    [InlineData("md5")]
    [InlineData("sha1")]
    [InlineData("partial gap")]
    [InlineData("captured zero")]
    [InlineData("fault")]
    [InlineData("no native descriptor")]
    [InlineData("noncanonical")]
    [InlineData("nonblank")]
    [InlineData("cancel")]
    public async Task OnlyWholeCanonicalUnloggedGapBeforeFirstFileCanCommit(string obstacle)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var pages=DicJolietPrimaryExtentTests.Pages(false,false);
            if(obstacle=="between files")
            {
                foreach(int lba in new[]{33,34}){System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pages[lba].AsSpan(70),55);System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pages[lba].AsSpan(74),55);}
                pages[55]=pages[51].ToArray();pages[51]=new byte[2048];
            }
            var wantedPages=pages.Select(p=>p.ToArray()).ToArray();
            for(int n=obstacle=="between files"?51:35;n<(obstacle=="between files"?55:obstacle=="partial gap"?49:50);n++)Array.Fill(wantedPages[n],(byte)0x58);
            byte[] before=DicJolietPrimaryExtentTests.Raw(pages,1),expected=DicJolietPrimaryExtentTests.Raw(wantedPages,1);
            if(obstacle=="noncanonical")before[35*2352+12]^=1;
            if(obstacle=="nonblank")before[35*2352+16]=1;
            string image=Path.Combine(root,"image.bin"),target=Path.Combine(root,"target.bin"),main=Path.Combine(root,"disc_mainInfo.txt");
            File.WriteAllBytes(image,before);File.WriteAllBytes(target,expected);var dump=new StringBuilder();DicJolietPrimaryExtentTests.Dump(dump,16,pages[16]);File.WriteAllText(main,dump.ToString());
            var hasher=new HashCalculationService();var baseline=await hasher.CalculateAsync(image,new());var targetHashes=await hasher.CalculateAsync(target,new());
            var inspection=new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,pages.Length,
                [new("/A",50,4,null,null),new("/B",obstacle=="between files"?55u:51u,5,null,null)],"",2,0,SkeletonSourceKind.DiscImageCreator,
                targetHashes.Hashes["CRC32"],obstacle=="md5"?new string('0',32):targetHashes.Hashes["MD5"],obstacle=="sha1"?new string('0',40):targetHashes.Hashes["SHA-1"],CompanionPaths:obstacle=="no native descriptor"?[]:[main]);
            if(obstacle=="captured zero")inspection=inspection with{DicExactZeroSectorLbas=new HashSet<long>{35}};
            if(obstacle=="fault")inspection=inspection with{DicUnresolvedEccEdcMismatchLbas=new HashSet<long>{35}};
            using var stop=new CancellationTokenSource();if(obstacle=="cancel")stop.Cancel();
            var service=new DicPreFilePaddingRecoveryService();
            if(obstacle=="cancel")await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.TryRecoverAsync(inspection,image,baseline,token:stop.Token));
            else Assert.Equal(obstacle is "match" or "between files",await service.TryRecoverAsync(inspection,image,baseline) is not null);
            Assert.Equal(obstacle is "match" or "between files"?expected:before,File.ReadAllBytes(image));Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));
        }
        finally{Directory.Delete(root,true);}
    }
}
