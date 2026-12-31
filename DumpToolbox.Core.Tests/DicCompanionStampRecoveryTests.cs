using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicCompanionStampRecoveryTests
{
    const string Source = "MKI Sun Jan  2 03:04:05 2005\nmkisofs 2.01 X -joliet -R -l -VOLD -oc:\\Build\\OLD.iso c:\\Build\\OLD";
    const string Expected = "MKI Tue Mar  1 01:02:03 2005\nmkisofs 2.01 X -joliet -R -l -VNEW -oc:\\Build\\NEW.iso c:\\Build\\NEW";

    [Theory]
    [InlineData(2048, false, "text")]
    [InlineData(2352, false, "text")]
    [InlineData(2352, true, "text")]
    [InlineData(2048, true, "iso")]
    [InlineData(2352, true, "bin")]
    [InlineData(2352, true, "mode2")]
    public async Task ExplicitCompanionCanCombineWithLoggedRockRidgeAndMatchEveryHash(int size, bool rr, string sourceKind)
        => await Verify(size, rr, sourceKind, "", true);

    [Theory]
    [InlineData("wrong MD5")]
    [InlineData("wrong SHA1")]
    [InlineData("wrong CRC")]
    [InlineData("no strong hash")]
    [InlineData("captured destination")]
    [InlineData("captured zero")]
    [InlineData("occupied destination")]
    [InlineData("nonzero destination")]
    [InlineData("missing primary proof")]
    [InlineData("missing terminator proof")]
    [InlineData("wrong length")]
    [InlineData("opt out")]
    public async Task RejectsUnverifiedOrContradictoryEvidenceWithoutChangingOutput(string obstacle)
        => await Verify(2352, true, "text", obstacle, false);

    [Theory]
    [InlineData("MD5 only")]
    [InlineData("SHA1 only")]
    [InlineData("Mode2 target")]
    [InlineData("shared pipeline")]
    public async Task StrongHashWithoutCrcIsStillVerified(string hashes)
        => await Verify(2048, true, "text", hashes, true);

    [Fact]
    public void TemplateOnlyChangesLoggedFieldsAndPreservesOtherPathComponents()
    {
        byte[] pvd = Pvd("NEW");
        var bytes = DicCompanionStampRecoveryService.CreatePayload(Source, pvd);
        Assert.NotNull(bytes); Assert.Equal(Expected, Encoding.ASCII.GetString(bytes!).TrimEnd('\0'));
        var nested = DicCompanionStampRecoveryService.CreatePayload(Source.Replace("c:\\Build", "c:\\OLD\\Build"), pvd);
        Assert.Contains("c:\\OLD\\Build\\NEW.iso", Encoding.ASCII.GetString(nested!));
        Assert.Null(DicCompanionStampRecoveryService.CreatePayload(Source.Replace("OLD.iso", "unrelated.iso"), pvd));
        Assert.Null(DicCompanionStampRecoveryService.CreatePayload(Source.Replace("MKI ", "BAD "), pvd));
        pvd[813] = 0; Assert.Null(DicCompanionStampRecoveryService.CreatePayload(Source, pvd));
    }

    [Fact]
    public async Task ReaderRejectsTruncatedAndNonStampSources()
    {
        using var temp = new Temp();string file=Path.Combine(temp.Path,"invalid.bin");
        await File.WriteAllBytesAsync(file,new byte[2048]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>DicCompanionStampRecoveryService.ReadStampAsync(file));
    }

    static async Task Verify(int size, bool rr, string sourceKind, string obstacle, bool expected)
    {
        using var temp = new Temp();string output=Path.Combine(temp.Path,"rebuilt.bin"),target=Path.Combine(temp.Path,"target.bin"),companion=Path.Combine(temp.Path,"companion.txt");
        byte[] before=Image(size,false,false,rr,obstacle=="Mode2 target"),correct=Image(size,true,rr,rr,obstacle=="Mode2 target");
        if(obstacle=="nonzero destination")before[18*size+(size==2048?0:16)]=42;
        if(obstacle=="wrong length")Array.Resize(ref before,before.Length-1);
        await File.WriteAllBytesAsync(output,before);await File.WriteAllBytesAsync(target,correct);
        if(sourceKind=="text")await File.WriteAllTextAsync(companion,Source,new UTF8Encoding(true));
        else{
            companion=Path.Combine(temp.Path,"companion."+(sourceKind=="iso"?"iso":"bin"));
            int companionSize=sourceKind=="iso"?2048:2352;var bytes=Image(companionSize,false,false,false,sourceKind=="mode2");
            var pvd=Pvd("OLD");Put(bytes,companionSize,16,pvd,sourceKind=="mode2");var stamp=new byte[2048];Encoding.ASCII.GetBytes(Source).CopyTo(stamp,0);Put(bytes,companionSize,18,stamp,sourceKind=="mode2");await File.WriteAllBytesAsync(companion,bytes);
            Assert.Equal(Source,await DicCompanionStampRecoveryService.ReadStampAsync(companion));
        }
        var hash=await new HashCalculationService().CalculateAsync(target,new());
        string? crc=obstacle is "MD5 only" or "SHA1 only"?null:obstacle=="wrong CRC"?"00000000":hash.Hashes["CRC32"];
        string? md5=obstacle is "no strong hash" or "SHA1 only"?null:obstacle=="wrong MD5"?new('0',32):hash.Hashes["MD5"];
        string? sha=obstacle is "no strong hash" or "MD5 only"?null:obstacle=="wrong SHA1"?new('0',40):hash.Hashes["SHA-1"];
        var proof=new HashSet<long>{16,17,25};if(obstacle=="captured destination")proof.Add(18);if(obstacle=="missing primary proof")proof.Remove(16);if(obstacle=="missing terminator proof")proof.Remove(17);
        var inspection=new SkeletonInspectionResult(output,"",size==2048?SkeletonImageKind.Cooked2048:SkeletonImageKind.Raw2352,size,0,40,
            obstacle=="occupied destination"?[new SkeletonContentEntry("/DATA",18,10,null,null)]:[],"",0,0,SkeletonSourceKind.DiscImageCreator,crc,md5,sha)
            {DicExactMainInfoLbas=proof,DicExactZeroSectorLbas=obstacle=="captured zero"?new HashSet<long>{18}:new HashSet<long>()};
        bool recovered;
        if(obstacle=="shared pipeline")
        {
            var baseline=await new HashCalculationService().CalculateAsync(output,new());
            var result=await new DicRebuildRecoveryService().TryRecoverAsync(inspection,new(output,0,0,before.Length),
                new Dictionary<string,SkeletonSourceMatch>(),temp.Path,new(true,0,0,0,"test",[]),false,baseline,companionStampPaths:[companion]);
            recovered=result==true;
        }
        else recovered=await new DicCompanionStampRecoveryService().TryRecoverAsync(inspection,output,obstacle=="opt out"?[]:[companion]) is not null;
        Assert.Equal(expected,recovered);Assert.Equal(expected?correct:before,await File.ReadAllBytesAsync(output));
        Assert.Empty(Directory.GetFiles(temp.Path,"*.companion-stamp-candidate"));
        Assert.True(File.Exists(companion));
    }
    static byte[] Pvd(string volume)
    {
        var p=new byte[2048];p[0]=1;"CD001"u8.CopyTo(p.AsSpan(1));p[6]=1;Array.Fill(p,(byte)' ',40,32);Encoding.ASCII.GetBytes(volume).CopyTo(p,40);
        "MKISOFS ISO 9660 FILESYSTEM BUILDER"u8.CopyTo(p.AsSpan(574));"2005030101020300"u8.CopyTo(p.AsSpan(813));Both(p.AsSpan(80,8),40);Record(p.AsSpan(156),25);return p;
    }
    static byte[] Image(int size,bool stamp,bool rock,bool rootLink,bool mode2=false)
    {
        var image=new byte[size*40];for(int l=0;l<40;l++)Put(image,size,l,new byte[2048],mode2);Put(image,size,16,Pvd("NEW"),mode2);
        var end=new byte[2048];end[0]=255;"CD001"u8.CopyTo(end.AsSpan(1));end[6]=1;Put(image,size,17,end,mode2);
        var root=new byte[2048];Record(root,25);
        if(rootLink){root[0]=69;new byte[]{(byte)'S',(byte)'P',7,1,190,239,0}.CopyTo(root,34);root[41]=(byte)'C';root[42]=(byte)'E';root[43]=28;root[44]=1;Both(root.AsSpan(45,8),30);Both(root.AsSpan(53,8),0);Both(root.AsSpan(61,8),(uint)DicRockRidgeRecovery.ExtensionReference().Length);}
        Put(image,size,25,root,mode2);
        if(stamp){var p=new byte[2048];Encoding.ASCII.GetBytes(Expected).CopyTo(p,0);Put(image,size,18,p,mode2);}
        if(rock){var p=new byte[2048];DicRockRidgeRecovery.ExtensionReference().CopyTo(p,0);Put(image,size,30,p,mode2);}return image;
    }
    static void Put(byte[] image,int size,int lba,byte[] payload,bool mode2=false){if(size==2048)payload.CopyTo(image,lba*size);else if(mode2)SkeletonResurrectionService.BuildMode2Form1Sector(lba,payload,0,0,8,0,image.AsSpan(lba*size,size));else SkeletonResurrectionService.BuildMode1Sector(lba,payload,image.AsSpan(lba*size,size));}
    static void Both(Span<byte> bytes,uint n){BinaryPrimitives.WriteUInt32LittleEndian(bytes,n);BinaryPrimitives.WriteUInt32BigEndian(bytes[4..],n);}
    static void Record(Span<byte> r,uint lba){r[0]=34;Both(r.Slice(2,8),lba);Both(r.Slice(10,8),2048);r[25]=2;r[28]=r[31]=r[32]=1;}
    sealed class Temp:IDisposable{public string Path{get;}=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"companion-stamp-tests-"+Guid.NewGuid().ToString("N"));public Temp()=>Directory.CreateDirectory(Path);public void Dispose()=>Directory.Delete(Path,true);}
}
