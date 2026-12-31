namespace DumpToolbox.Core.Tests;

public sealed class DicRepeatedAddressTailRecoveryTests
{
    private sealed class Fixture : IDisposable
    {
        public string Folder { get; } = Path.Combine(Path.GetTempPath(),"dic-repeated-tail-"+Guid.NewGuid().ToString("N"));
        public string Image => Path.Combine(Folder,"source.bin");
        public string Log => Path.Combine(Folder,"native_EccEdc.txt");
        public byte[] Original { get; }
        public byte[] Expected { get; }
        public SkeletonInspectionResult Inspection { get; }
        public Fixture(string variant="valid",int run=3)
        {
            Directory.CreateDirectory(Folder);int sectors=run+5;Original=new byte[sectors*2352];var lines=new List<string>();
            for(int lba=0;lba<sectors;lba++)
            {
                var frame=new byte[2352];CdRawSectorCodec.InitializeSector(frame,lba,1);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);frame.CopyTo(Original,lba*2352);
                int logged=lba<5?lba:5;if(variant=="gapped"&&lba==sectors-1)logged=lba;
                var header=new byte[2352];CdRawSectorCodec.InitializeSector(header,logged,1);
                if(variant=="bad-msf"&&lba==sectors-1)header[14]++;
                int mode=variant=="mode2"&&lba>=5?2:1;
                lines.Add($"LBA[{logged}, 0x{logged:x}], MSF[{header[12]:X2}:{header[13]:X2}:{header[14]:X2}], mode {mode}"+(lba>=5?" User data vs. ecc/edc doesn't match":""));
            }
            Expected=(byte[])Original.Clone();var body=Original.AsSpan(4*2352,2352).ToArray();CdRawSectorCodec.WriteSectorAddress(5,body);
            for(int lba=5;lba<sectors;lba++)body.CopyTo(Expected,lba*2352);
            if(variant=="count")lines.RemoveAt(0);
            if(variant=="malformed")lines[1]="LBA[invalid record]";
            if(variant=="anchor")Original[4*2352+2064]^=1;
            if(variant=="payload")Original[(sectors-1)*2352+16]=1;
            File.WriteAllBytes(Image,Original);File.WriteAllLines(Log,lines);
            Inspection=new(Image,"",SkeletonImageKind.Raw2352,2352,0,sectors,[],"TEST",0,0,SkeletonSourceKind.DiscImageCreator,CompanionPaths:[Log]);
        }
        public void Dispose()=>Directory.Delete(Folder,true);
    }

    [Theory]
    [InlineData("valid",3,true)]
    [InlineData("valid",32,true)]
    [InlineData("valid",33,false)]
    [InlineData("valid",1,false)]
    [InlineData("count",3,false)]
    [InlineData("malformed",3,false)]
    [InlineData("gapped",3,false)]
    [InlineData("bad-msf",3,false)]
    [InlineData("mode2",3,false)]
    [InlineData("anchor",3,false)]
    [InlineData("payload",3,false)]
    public void CandidateRequiresCompleteNativeTailAndEqualPayloads(string variant,int run,bool accepted)
    {
        using var f=new Fixture(variant,run);
        var patches=DicRepeatedAddressTailRecoveryService.Preview(f.Inspection,f.Image);
        Assert.Equal(accepted,patches.Count>0);
        Assert.Equal(f.Original,File.ReadAllBytes(f.Image));
        if(accepted){var actual=(byte[])f.Original.Clone();foreach(var p in patches)p.Replacement.CopyTo(actual,(int)p.Offset);Assert.Equal(f.Expected,actual);}
    }

    [Fact]
    public void AmbiguousLogsOrConflictingExactCaptureTakePrecedence()
    {
        using var f=new Fixture();string extra=Path.Combine(f.Folder,"other_EccEdc.txt");File.Copy(f.Log,extra);
        Assert.Empty(DicRepeatedAddressTailRecoveryService.Preview(f.Inspection with{CompanionPaths=[f.Log,extra]},f.Image));
        Assert.Empty(DicRepeatedAddressTailRecoveryService.Preview(f.Inspection with{DicExactRawSectorOverrides=new Dictionary<long,byte[]>{{5,new byte[2352]}}},f.Image));
    }

    [Theory]
    [InlineData(true,true)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(false,false)]
    public async Task EverySuppliedStrongHashMustMatchBeforeReplacingOutput(bool md5,bool sha1)
    {
        using var f=new Fixture();string expected=Path.Combine(f.Folder,"expected.bin");await File.WriteAllBytesAsync(expected,f.Expected);
        var hasher=new HashCalculationService();var baseline=await hasher.CalculateAsync(f.Image,new());var target=await hasher.CalculateAsync(expected,new());
        var i=f.Inspection with{ExpectedImageCrc32=target.Hashes["CRC32"],ExpectedImageMd5=md5?target.Hashes["MD5"]:new string('0',32),ExpectedImageSha1=sha1?target.Hashes["SHA-1"]:new string('0',40)};
        var actual=await new DicRepeatedAddressTailRecoveryService().TryRecoverAsync(i,f.Image,baseline);
        Assert.Equal(md5&&sha1,actual is not null);Assert.Equal(md5&&sha1?f.Expected:f.Original,await File.ReadAllBytesAsync(f.Image));
        Assert.Empty(Directory.GetFiles(f.Folder,"*.poweriso-candidate"));
    }
}
