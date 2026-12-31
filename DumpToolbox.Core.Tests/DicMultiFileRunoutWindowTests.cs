using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicMultiFileRunoutWindowTests
{
    [Theory]
    [InlineData("direct")][InlineData("shared")]
    [InlineData("crc")][InlineData("md5")][InlineData("sha1")][InlineData("no-strong")]
    [InlineData("tail-live")][InlineData("tail-recipe")][InlineData("tail-nonzero")][InlineData("tail-ecc")]
    [InlineData("source-bytes")][InlineData("source-length")][InlineData("source-overlap")][InlineData("source-padding")]
    [InlineData("missing")][InlineData("image-source")][InlineData("no-native")][InlineData("partial-capture")]
    [InlineData("error-capture")]
    [InlineData("outside-window")][InlineData("cancel")]
    public async Task ReplaysFileBoundariesAndZeroPaddingOnlyAfterEveryTargetHashMatches(string fault)
    {
        using var f=new Fixture(fault=="outside-window"?640:96);await f.Prepare();
        var i=f.Inspection;var matches=new Dictionary<string,SkeletonSourceMatch>(f.Matches);
        if(fault=="crc")i=i with{ExpectedImageCrc32="00000000"};
        if(fault=="md5")i=i with{ExpectedImageMd5=new string('0',32)};
        if(fault=="sha1")i=i with{ExpectedImageSha1=new string('0',40)};
        if(fault=="no-strong")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};
        if(fault=="no-native")i=i with{CompanionPaths=[]};
        if(fault=="tail-live")i=i with{Entries=i.Entries.Append(new("/live",(uint)f.Volume,1,null,null)).ToArray()};
        if(fault=="tail-recipe")i=i with{DicExactZeroSectorLbas=new HashSet<long>{f.Volume}};
        if(fault=="source-overlap")i=i with{Entries=i.Entries.Append(new("/overlap",82,1,null,null)).ToArray()};
        var b=File.ReadAllBytes(f.Image);
        if(fault=="tail-nonzero"){b[f.Volume*2352+16]=5;SkeletonResurrectionService.RebuildForm1ProtectionFields(b.AsSpan(f.Volume*2352,2352));}
        if(fault=="tail-ecc")b[f.Volume*2352+2248]^=1;
        if(fault=="source-padding")
        {
            b[82*2352+16+1000]=6;SkeletonResurrectionService.RebuildForm1ProtectionFields(b.AsSpan(82*2352,2352));
            byte[] target=File.ReadAllBytes(f.Target);b.AsSpan(82*2352,2352).CopyTo(target.AsSpan(82*2352,2352));File.WriteAllBytes(f.Target,target);
            var h=await new HashCalculationService().CalculateAsync(f.Target,new());i=i with{ExpectedImageCrc32=h.Hashes["CRC32"],ExpectedImageMd5=h.Hashes["MD5"],ExpectedImageSha1=h.Hashes["SHA-1"]};
        }
        File.WriteAllBytes(f.Image,b);
        if(fault=="source-bytes"){using var s=File.OpenWrite(matches["/B"].SourcePath);s.WriteByte(0);}
        if(fault=="source-length"){using var s=File.OpenWrite(matches["/B"].SourcePath);s.SetLength(2499);}
        if(fault=="missing")matches.Remove("/B");
        if(fault=="image-source")matches["/B"]=matches["/B"] with{SourceImageLba=83};
        if(fault=="partial-capture")f.CapturePartial();
        if(fault=="error-capture")i=i with{CompanionPaths=i.CompanionPaths!.Append(f.CaptureRawError()).ToArray()};
        byte[] before=File.ReadAllBytes(f.Image);var baseline=await new HashCalculationService().CalculateAsync(f.Image,new());
        var service=new DicPostVolumeReplayRecoveryService();using var stop=new CancellationTokenSource();
        var progress=new Inline(s=>{if(fault=="cancel"&&s.StartsWith("POST-VOLUME MULTI-FILE WINDOW:"))stop.Cancel();});
        bool expected=fault is "direct" or "shared";
        if(fault=="cancel")await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.TryRecoverMultiFileWindowAsync(i,f.Image,matches,f.Sources,baseline,progress,stop.Token));
        else if(fault=="shared")Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i,new(f.Image,3,0,baseline.FileLength),matches,f.Sources,new(false,0,0,0,"no Joliet",[]),false,baseline));
        else Assert.Equal(expected,await service.TryRecoverMultiFileWindowAsync(i,f.Image,matches,f.Sources,baseline,progress) is not null);
        Assert.Equal(expected?File.ReadAllBytes(f.Target):before,File.ReadAllBytes(f.Image));
        if(fault=="direct"){Assert.Equal(1,service.MultiFileWindowCrcCandidates);Assert.InRange(service.MultiFileWindowScreens,1,16384);}
        Assert.Empty(Directory.GetFiles(f.Root,"*.poweriso-candidate"));
        using var released=File.OpenWrite(matches["/A"].SourcePath);
    }

    internal sealed class Fixture(int volume):IDisposable
    {
        public int Volume=>volume;const int Tail=166;
        public string Root{get;}=Path.Combine(Path.GetTempPath(),"dic-multifile-runout-"+Guid.NewGuid().ToString("N"));
        public string Sources=>Path.Combine(Root,"files");public string Image=>Path.Combine(Root,"base.bin");public string Target=>Path.Combine(Root,"target.bin");
        string Main=>Path.Combine(Root,"disc_mainInfo.txt");string Log=>Path.Combine(Root,"disc_volDesc.txt");
        public Dictionary<string,SkeletonSourceMatch> Matches{get;}=[];
        public SkeletonInspectionResult Inspection{get;private set;}=null!;
        public async Task Prepare()
        {
            Directory.CreateDirectory(Sources);var bytes=new byte[(volume+Tail)*2352];
            for(int n=0;n<volume+Tail;n++)SkeletonResurrectionService.BuildMode1Sector(n,new byte[2048],bytes.AsSpan(n*2352,2352));
            var pvd=new byte[2048];pvd[0]=pvd[6]=1;"CD001"u8.CopyTo(pvd.AsSpan(1));Both(pvd.AsSpan(80),(uint)volume);Both(pvd.AsSpan(132),10);pvd[129]=pvd[130]=8;
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140),19);BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148),20);DicJolietPrimaryExtentTests.Record(pvd.AsSpan(156),24,2048,true,[0]);
            SkeletonResurrectionService.BuildMode1Sector(16,pvd,bytes.AsSpan(16*2352,2352));
            var random=new Random(71);
            void Add(string name,uint lba,int length)
            {
                var data=new byte[length];random.NextBytes(data);data[0]=97;string path=Path.Combine(Sources,name);File.WriteAllBytes(path,data);
                var entry=new SkeletonContentEntry("/"+name,lba,length,null,null);Matches[entry.Path]=new(entry,path,"",false,"exact ordinary file",name);
                for(int n=0;n<(length+2047)/2048;n++){var part=new byte[2048];data.AsSpan(n*2048,Math.Min(2048,length-n*2048)).CopyTo(part);SkeletonResurrectionService.BuildMode1Sector(lba+n,part,bytes.AsSpan(((int)lba+n)*2352,2352));}
            }
            Add("A",81,3000);Add("B",83,2500);Add("C",85,4096);
            var target=bytes.ToArray();for(int n=0;n<4;n++)SkeletonResurrectionService.BuildMode1Sector(volume+n,bytes.AsSpan((82+n)*2352+16,2048),target.AsSpan((volume+n)*2352,2352));
            File.WriteAllBytes(Image,bytes);File.WriteAllBytes(Target,target);
            var text=new StringBuilder("========== Check Volume Descriptor ==========\n");DicJolietPrimaryExtentTests.Dump(text,16,pvd);File.WriteAllText(Main,text.ToString());File.WriteAllText(Log,"Volume Descriptor Type: 1\n");
            var h=await new HashCalculationService().CalculateAsync(Target,new());Inspection=new(Image,Log,SkeletonImageKind.Raw2352,2352,0,volume+Tail,Matches.Values.Select(m=>m.Entry).ToArray(),"",3,0,SkeletonSourceKind.DiscImageCreator,h.Hashes["CRC32"],h.Hashes["MD5"],h.Hashes["SHA-1"],CompanionPaths:[Main]);
        }
        public void CapturePartial()
        {
            byte[] frame=File.ReadAllBytes(Image).AsSpan(volume*2352,2352).ToArray();CdPregapScrambleService.ScrambleSectorInPlace(frame);const int size=80;var shifted=new byte[2352];frame.AsSpan(0,size).CopyTo(shifted.AsSpan(2352-size));
            var text=new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n");DicJolietPrimaryExtentTests.Dump(text,volume,shifted);File.AppendAllText(Main,text.ToString());
        }
        public string CaptureRawError()
        {
            var frame=File.ReadAllBytes(Image).AsSpan(volume*2352,2352).ToArray();
            string path=Path.Combine(Root,"disc_mainError.txt");var text=new StringBuilder($"LBA[{volume}, test]: Invalid mode. Skip descrambling\n========== LBA[{volume}, test] Main Channel ==========\n");
            for(int n=0;n<2352;n+=16)text.AppendLine($"{n:X4} : "+string.Join(" ",frame.AsSpan(n,Math.Min(16,2352-n)).ToArray().Select(b=>b.ToString("X2"))));
            File.WriteAllText(path,text.ToString());Assert.Contains((long)volume,DicRawErrorRecoveryService.ReadCaptures(path,CancellationToken.None).Keys);return path;
        }
        static void Both(Span<byte> b,uint n){BinaryPrimitives.WriteUInt32LittleEndian(b,n);BinaryPrimitives.WriteUInt32BigEndian(b[4..],n);}
        public void Dispose(){if(Directory.Exists(Root))Directory.Delete(Root,true);}
    }
    sealed class Inline(Action<string> action):IProgress<string>{public void Report(string value)=>action(value);}
}
