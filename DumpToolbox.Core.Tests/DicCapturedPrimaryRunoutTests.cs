using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicCapturedPrimaryRunoutTests
{
    [Theory]
    [InlineData(1,"direct")][InlineData(2,"direct")][InlineData(3,"direct")][InlineData(1,"shared")]
    [InlineData(1,"md5")][InlineData(1,"sha1")][InlineData(1,"no-strong")]
    [InlineData(1,"no-native")][InlineData(1,"partial-capture")][InlineData(1,"captured-supplementary")]
    [InlineData(1,"source-capture")][InlineData(1,"source-bytes")][InlineData(1,"source-image")]
    [InlineData(1,"parent-pointer")][InlineData(1,"cancel")]
    public async Task CapturedPrimaryLengthsComposeWithReconstructedOrdinaryEofAndRunout(int policy,string fault)
    {
        using var f=new DicMultiFileRunoutWindowTests.Fixture(220);await f.Prepare();
        var b=File.ReadAllBytes(f.Image);var target=File.ReadAllBytes(f.Target);
        void Frame(int lba,byte[] payload,byte[] output)=>SkeletonResurrectionService.BuildMode1Sector(lba,payload,output.AsSpan(lba*2352,2352));
        var pvd=b.AsSpan(16*2352+16,2048).ToArray();var svd=pvd.ToArray();svd[0]=2;svd[88]=0x25;svd[89]=0x2f;svd[90]=0x45;
        BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(140),21);BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(148),22);
        DicJolietPrimaryExtentTests.Record(svd.AsSpan(156),40,4096,true,[0]);
        var table=new byte[2048];table[0]=1;BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(2),24);BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(6),1);
        var native=new byte[2048];int next=DicJolietPrimaryExtentTests.Record(native,24,2048,true,[0]);DicJolietPrimaryExtentTests.Record(native.AsSpan(next),24,2048,true,[1]);
        var supplementary=new byte[2048];next=DicJolietPrimaryExtentTests.Record(supplementary,40,4096,true,[0]);DicJolietPrimaryExtentTests.Record(supplementary.AsSpan(next),40,4096,true,[1]);
        if(fault=="parent-pointer"){BinaryPrimitives.WriteUInt32LittleEndian(supplementary.AsSpan(next+2),24);BinaryPrimitives.WriteUInt32BigEndian(supplementary.AsSpan(next+6),24);}
        foreach(var item in new[]{(17,svd),(19,table),(24,native),(40,supplementary)}){Frame(item.Item1,item.Item2,b);Frame(item.Item1,item.Item2,target);}
        var altered=supplementary.ToArray();int at=0;
        for(int n=0;n<2;n++){if((policy&(1<<n))!=0)BinaryPrimitives.WriteUInt32BigEndian(altered.AsSpan(at+14),2048);at+=altered[at];}
        Frame(40,altered,target);
        // This slack is already independently constructed in the baseline. Only
        // ordinary-file prefixes authenticate ownership of its source sectors.
        foreach(var item in new[]{("/A",82,0),("/B",84,2)})
        {
            var m=f.Matches[item.Item1];var file=File.ReadAllBytes(m.SourcePath);int count=file.Length%2048;
            var payload=b.AsSpan(item.Item2*2352+16,2048).ToArray();file.AsSpan(0,2048-count).CopyTo(payload.AsSpan(count));
            Frame(item.Item2,payload,b);Frame(item.Item2,payload,target);Frame(f.Volume+item.Item3,payload,target);
        }
        File.WriteAllBytes(f.Image,b);File.WriteAllBytes(f.Target,target);
        string main=Path.Combine(f.Root,"disc_mainInfo.txt");var text=new StringBuilder("========== Check Volume Descriptor ==========\n");
        foreach(var item in new[]{(16,pvd),(19,table),(24,native)})DicJolietPrimaryExtentTests.Dump(text,item.Item1,item.Item2);
        if(fault!="partial-capture")DicJolietPrimaryExtentTests.Dump(text,17,svd);
        if(fault=="captured-supplementary")DicJolietPrimaryExtentTests.Dump(text,40,supplementary);
        if(fault=="source-capture")DicJolietPrimaryExtentTests.Dump(text,82,b.AsSpan(82*2352+16,2048).ToArray());
        File.WriteAllText(main,text.ToString());
        var h=await new HashCalculationService().CalculateAsync(f.Target,new());var i=f.Inspection with{ExpectedImageCrc32=h.Hashes["CRC32"],ExpectedImageMd5=h.Hashes["MD5"],ExpectedImageSha1=h.Hashes["SHA-1"]};
        if(fault=="md5")i=i with{ExpectedImageMd5=new string('0',32)};
        if(fault=="sha1")i=i with{ExpectedImageSha1=new string('0',40)};
        if(fault=="no-strong")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};
        if(fault=="no-native")i=i with{CompanionPaths=[]};
        var matches=new Dictionary<string,SkeletonSourceMatch>(f.Matches);
        if(fault=="source-image")matches["/A"]=matches["/A"] with{SourceImageLba=81};
        if(fault=="source-bytes"){using var file=File.OpenWrite(matches["/A"].SourcePath);file.Position=2048;file.WriteByte(0);}
        var baseline=await new HashCalculationService().CalculateAsync(f.Image,new());var service=new DicPostVolumeReplayRecoveryService();
        using var stop=new CancellationTokenSource();var progress=new Capture(s=>{if(fault=="cancel"&&s.StartsWith("POST-VOLUME MULTI-FILE WINDOW:"))stop.Cancel();});
        // An exact native source capture agrees with the already constructed
        // source block. It is additional evidence, not a destination overwrite.
        bool good=fault is "direct" or "shared" or "source-capture";
        if(fault=="cancel")await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.TryRecoverCapturedPrimaryWindowAsync(i,f.Image,matches,f.Sources,baseline,progress,stop.Token));
        else if(fault=="shared")Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i,new(f.Image,3,0,baseline.FileLength),matches,f.Sources,new(false,0,0,0,"",[]),false,baseline));
        else Assert.Equal(good,await service.TryRecoverCapturedPrimaryWindowAsync(i,f.Image,matches,f.Sources,baseline,progress) is not null);
        Assert.Equal(good?target:b,File.ReadAllBytes(f.Image));Assert.Empty(Directory.GetFiles(f.Root,"*.poweriso-candidate"));
    }
    sealed class Capture(Action<string> action):IProgress<string>{public void Report(string value)=>action(value);}
}
