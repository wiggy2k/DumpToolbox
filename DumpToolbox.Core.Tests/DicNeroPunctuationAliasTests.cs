using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicNeroPunctuationAliasTests
{
    [Fact]
    public async Task IndependentlyOwnedFamilyKeepsItsOrderWithoutBlockingAnAmbiguousFamily()
    {
        using var f=await Fixture.Create(0);
        string z=Path.Combine(f.Sources,"anchored_Z.dat"),a=Path.Combine(f.Sources,"anchored__A.dat");
        File.WriteAllBytes(z,[5,6,7]);File.WriteAllBytes(a,[8,9,1,2]);
        var first=new SkeletonContentEntry("/ANCHORED.DAT",54,3,null,null,RequiresSource:true);
        var second=new SkeletonContentEntry("/ANCHORE2.DAT",55,4,null,null,RequiresSource:true);
        f.Matches[first.Path]=new(first,z,"",false,"exact","anchored_Z.dat");
        f.Matches[second.Path]=new(second,a,"",false,"exact","anchored__A.dat");
        var baseline=new Dictionary<string,SkeletonSourceMatch>(f.Standard) { [first.Path]=f.Matches[first.Path],[second.Path]=f.Matches[second.Path] };
        var i=f.Inspection with {Entries=f.Inspection.Entries.Concat(new[]{first,second}).ToArray()};
        var p=Assert.Single(SkeletonResurrectionService.BuildNeroPunctuationAliasPlans(i,f.Matches,f.Sources,default,[baseline]));
        Assert.Equal(f.Alpha,p[f.First.Path].SourcePath);Assert.Equal(f.Zed,p[f.Second.Path].SourcePath);
        Assert.Equal(f.Matches[first.Path],p[first.Path]);Assert.Equal(f.Matches[second.Path],p[second.Path]);
    }

    [Theory]
    [InlineData(null,true)]
    [InlineData("different bytes",false)]
    [InlineData("fixed identity",false)]
    [InlineData("empty native member",false)]
    [InlineData("missing payload",false)]
    [InlineData("other writer",false)]
    [InlineData("other kind",false)]
    [InlineData("image source",false)]
    [InlineData("outside",false)]
    [InlineData("other payload",false)]
    [InlineData("tied punctuation keys",false)]
    [InlineData("native gap",false)]
    public async Task PlannerRetainsClosurePayloadsOwnersAndOriginals(string? obstacle,bool expected)
    {
        using var f=await Fixture.Create(0);var i=f.Inspection;var baseline=new Dictionary<string,SkeletonSourceMatch>(f.Standard);
        if(obstacle=="different bytes")File.WriteAllBytes(f.Alpha,[9,9,9,9]);
        if(obstacle=="fixed identity")f.Matches[f.First.Path]=f.Matches[f.First.Path] with {MatchMethod="exact",SourceRelativePath="counter_Z.dat"};
        if(obstacle=="empty native member")i=i with {Entries=i.Entries.Append(new("/COUNTER3.DAT",43,0,null,null)).ToArray()};
        if(obstacle=="missing payload")i=i with {Entries=i.Entries.Append(new("/MISSING.DAT",44,5,null,null,RequiresSource:true)).ToArray()};
        if(obstacle=="other writer")
        {byte[] bytes=File.ReadAllBytes(f.Image);bytes.AsSpan(16*2048+574,128).Clear();"OTHER"u8.CopyTo(bytes.AsSpan(16*2048+574));File.WriteAllBytes(f.Image,bytes);}
        if(obstacle=="other kind")i=i with {SourceKind=SkeletonSourceKind.Redumper};
        if(obstacle=="image source")f.Matches[f.First.Path]=f.Matches[f.First.Path] with {SourceImageLba=0};
        if(obstacle=="outside")
        {string outside=Path.Combine(f.Root,"outside.dat");File.WriteAllBytes(outside,[1,2,3,4]);baseline[f.Second.Path]=baseline[f.Second.Path] with {SourcePath=outside};}
        if(obstacle=="other payload")
        {
            string old=Path.Combine(f.Sources,"old.dat"),changed=Path.Combine(f.Sources,"changed.dat");File.WriteAllBytes(old,[1,1,1]);File.WriteAllBytes(changed,[9,9,9]);
            var entry=new SkeletonContentEntry("/UNRELATED.DAT",52,3,null,null,RequiresSource:true);i=i with {Entries=i.Entries.Append(entry).ToArray()};
            f.Matches[entry.Path]=new(entry,old,"",false,SkeletonResurrectionService.EquivalentDicPayloadMatchMethod);
            baseline[entry.Path]=new(entry,changed,"",false,"Nero primary-name allocator candidate","changed.dat");
        }
        if(obstacle=="tied punctuation keys")
        {string path=Path.Combine(f.Sources,"counter_A.dat");File.WriteAllBytes(path,[1,2,3,4]);baseline[f.First.Path]=baseline[f.First.Path] with {SourcePath=path,SourceRelativePath="counter_A.dat"};}
        if(obstacle=="native gap")i=i with {Entries=i.Entries.Select(e=>e==f.Second?e with {Path="/COUNTER3.DAT",DataLength=0}:e).ToArray()};
        byte[] before=File.ReadAllBytes(f.Image);
        var plans=SkeletonResurrectionService.BuildNeroPunctuationAliasPlans(i,f.Matches,f.Sources,default,[baseline]);
        Assert.Equal(expected,plans.Count==1);
        if(expected)
        {
            var p=Assert.Single(plans);Assert.Equal(f.Alpha,p[f.First.Path].SourcePath);Assert.Equal(f.Zed,p[f.Second.Path].SourcePath);
            Assert.Equal("ISO9660 exact relative path+filename+size",p[f.Anchor.Path].MatchMethod);
            Assert.False(DicLogImportService.MatchMethodProvesJolietIdentity(p[f.First.Path].MatchMethod));
            Assert.Equal(SkeletonResurrectionService.NeroPunctuationAliasCandidate,p[f.First.Path].MatchMethod);
        }
        Assert.Equal(before,File.ReadAllBytes(f.Image));Assert.Null(f.Matches[f.Second.Path].SourceRelativePath);
    }

    [Theory]
    [InlineData(0,null)]
    [InlineData(1,null)]
    [InlineData(2,null)]
    [InlineData(2,"CRC32")]
    [InlineData(2,"MD5")]
    [InlineData(2,"SHA-1")]
    [InlineData(2,"no strong hash")]
    public async Task AppNamingServiceTrustsTheNewOrderOnlyAfterEveryImageHashMatches(int mode,string? obstacle)
    {
        using var f=await Fixture.Create(mode);var i=f.Inspection;
        if(obstacle=="CRC32")i=i with {ExpectedImageCrc32="00000000"};
        if(obstacle=="MD5")i=i with {ExpectedImageMd5=new string('0',32)};
        if(obstacle=="SHA-1")i=i with {ExpectedImageSha1=new string('0',40)};
        if(obstacle=="no strong hash")i=i with {ExpectedImageMd5=null,ExpectedImageSha1=null};
        byte[] before=File.ReadAllBytes(f.Image);
        var r=await new DicNeroAliasRecoveryService().TryRecoverAsync(i,f.Matches,f.Sources);
        Assert.Equal(obstacle is null,r is not null);
        if(r is not null)
        {
            Assert.Equal(f.Target,File.ReadAllBytes(r.VerifiedImagePath));
            Assert.Equal(f.Alpha,r.Matches[f.First.Path].SourcePath);
            Assert.Equal("DIC whole-image hash-verified ambiguous source",r.Matches[f.First.Path].MatchMethod);
            File.Delete(r.VerifiedImagePath);
        }
        Assert.Equal(before,File.ReadAllBytes(f.Image));Assert.Null(f.Matches[f.First.Path].SourceRelativePath);
        Assert.Empty(Directory.GetDirectories(f.Root,".dic-naming-*"));
    }

    sealed class Fixture:IDisposable
    {
        public string Root {get;}=Path.Combine(Path.GetTempPath(),"nero-punctuation-"+Guid.NewGuid().ToString("N"));
        public string Sources=>Path.Combine(Root,"files");public string Image=>Path.Combine(Root,"input.bin");
        public string Alpha=>Path.Combine(Sources,"counter__A.dat");public string Zed=>Path.Combine(Sources,"counter_Z.dat");
        public SkeletonContentEntry First {get;}=new("/COUNTER_.DAT",40,4,null,null,RequiresSource:true);
        public SkeletonContentEntry Second {get;}=new("/COUNTER2.DAT",41,4,null,null,RequiresSource:true);
        public SkeletonContentEntry Anchor {get;}=new("/ANCHOR.DAT",50,3,null,null,RequiresSource:true);
        public SkeletonInspectionResult Inspection {get;private set;}=null!;
        public Dictionary<string,SkeletonSourceMatch> Matches {get;}=[];
        public Dictionary<string,SkeletonSourceMatch> Standard {get;private set;}=[];
        public byte[] Target {get;private set;}=[];
        public static async Task<Fixture> Create(int mode)
        {
            var f=new Fixture();Directory.CreateDirectory(f.Sources);File.WriteAllBytes(f.Alpha,[1,2,3,4]);File.WriteAllBytes(f.Zed,[1,2,3,4]);
            string anchor=Path.Combine(f.Sources,"anchor.dat");File.WriteAllBytes(anchor,[7,8,9]);
            foreach(string file in Directory.GetFiles(f.Sources))File.SetLastWriteTimeUtc(file,new DateTime(2000,1,1,0,0,0,DateTimeKind.Utc));
            File.WriteAllBytes(f.Image,ImageBytes(mode));string log=Path.Combine(f.Root,"disc_volDesc.txt");File.WriteAllText(log,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\n");
            f.Inspection=new(f.Image,log,mode==0?SkeletonImageKind.Cooked2048:SkeletonImageKind.Raw2352,mode==0?2048:2352,0,64,
                [f.First,f.Second,f.Anchor],"",0,0,SkeletonSourceKind.DiscImageCreator);
            foreach(var entry in new[]{f.First,f.Second})f.Matches[entry.Path]=new(entry,f.Zed,"",false,SkeletonResurrectionService.EquivalentDicPayloadMatchMethod);
            f.Matches[f.Anchor.Path]=new(f.Anchor,anchor,"",false,"ISO9660 exact relative path+filename+size","anchor.dat");
            f.Standard=new(f.Matches,StringComparer.OrdinalIgnoreCase)
            {
                [f.First.Path]=f.Matches[f.First.Path] with {SourcePath=f.Zed,SourceRelativePath="counter_Z.dat",MatchMethod="Nero primary-name allocator candidate"},
                [f.Second.Path]=f.Matches[f.Second.Path] with {SourcePath=f.Alpha,SourceRelativePath="counter__A.dat",MatchMethod="Nero primary-name allocator candidate"}
            };
            var desired=new Dictionary<string,SkeletonSourceMatch>(f.Standard,StringComparer.OrdinalIgnoreCase)
            {
                [f.First.Path]=f.Standard[f.First.Path] with {SourcePath=f.Alpha,SourceRelativePath="counter__A.dat"},
                [f.Second.Path]=f.Standard[f.Second.Path] with {SourcePath=f.Zed,SourceRelativePath="counter_Z.dat"}
            };
            string seed=Path.Combine(f.Root,"target-seed.bin"),target=Path.Combine(f.Root,"target.bin");File.Copy(f.Image,seed);
            var trial=f.Inspection with {SkeletonPath=seed};var update=await new DicLogImportService().ApplyMatchedJolietNamesAsync(trial,desired,f.Sources,true);
            Assert.True(update.Updated);await new SkeletonResurrectionService().ResurrectAsync(trial,desired,target,false);
            f.Target=File.ReadAllBytes(target);var h=await new HashCalculationService().CalculateAsync(target,new());
            f.Inspection=f.Inspection with {ExpectedImageCrc32=h.Hashes["CRC32"],ExpectedImageMd5=h.Hashes["MD5"],ExpectedImageSha1=h.Hashes["SHA-1"]};return f;
        }
        static byte[] ImageBytes(int mode)
        {
            var p=Enumerable.Range(0,64).Select(_=>new byte[2048]).ToArray();
            foreach(int l in new[]{16,17})
            {
                var d=p[l];d[0]=(byte)(l==16?1:2);"CD001"u8.CopyTo(d.AsSpan(1));d[6]=1;Both(d.AsSpan(80),64);Both(d.AsSpan(132),10);
                d[129]=d[130]=8;d[120]=d[123]=d[124]=d[127]=1;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140),(uint)(l==16?24:19));BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148),(uint)(l==16?25:20));
                Record(d.AsSpan(156),(uint)(l==16?29:21),2048,2,[0]);"NERO BURNING ROM"u8.CopyTo(d.AsSpan(574));
            }
            "%/E"u8.CopyTo(p[17].AsSpan(88));p[18][0]=255;"CD001"u8.CopyTo(p[18].AsSpan(1));p[18][6]=1;
            foreach(int l in new[]{19,20,24,25}){var d=p[l];d[0]=1;if(l is 19 or 24){BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(2),(uint)(l==19?21:29));d[6]=1;}else{BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(2),(uint)(l==20?21:29));d[7]=1;}}
            Record(p[29],29,2048,2,[0]);Record(p[29].AsSpan(34),29,2048,2,[1]);int at=68;
            foreach(var r in new[]{("COUNTER_.DAT;1",40u,4u),("COUNTER2.DAT;1",41u,4u),("ANCHOR.DAT;1",50u,3u)}){byte[] name=Encoding.ASCII.GetBytes(r.Item1);Record(p[29].AsSpan(at),r.Item2,r.Item3,0,name);at+=p[29][at];}
            Record(p[21],21,2048,2,[0]);Record(p[21].AsSpan(34),21,2048,2,[1]);
            if(mode==0)return p.SelectMany(b=>b).ToArray();
            var raw=new byte[64*2352];for(int l=0;l<64;l++)Iso2BinService.BuildRawSectorFromCooked(p[l],raw.AsSpan(l*2352,2352),l,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);return raw;
        }
        static void Both(Span<byte>b,uint n){BinaryPrimitives.WriteUInt32LittleEndian(b,n);BinaryPrimitives.WriteUInt32BigEndian(b[4..],n);}
        static void Record(Span<byte>b,uint l,uint n,byte flags,byte[]name){b[0]=(byte)(33+name.Length+(name.Length%2==0?1:0));Both(b[2..],l);Both(b[10..],n);b[18]=100;b[19]=b[20]=b[28]=b[31]=1;b[25]=flags;b[32]=(byte)name.Length;name.CopyTo(b[33..]);}
        public void Dispose()=>Directory.Delete(Root,true);
    }
}
