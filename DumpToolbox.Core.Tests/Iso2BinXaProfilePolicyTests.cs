using System.Buffers.Binary;
using System.Collections;
using System.Reflection;
using System.Text;

namespace DumpToolbox.Core.Tests;

// These checks cover metadata maps and individual sectors only.
public sealed class Iso2BinXaProfilePolicyTests : IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"xa-policy-"+Guid.NewGuid().ToString("N"));
    public Iso2BinXaProfilePolicyTests()=>Directory.CreateDirectory(root);
    public void Dispose()=>Directory.Delete(root,true);

    [Fact]
    public async Task TerminatorEofIsIndependentOfOtherDescriptorsAndKeepsOriginalMaps()
    {
        var maps=await Maps(Fixture());
        var original=Assert.Single(maps,m=>m.Name.StartsWith("Easy CD Creator 4"));
        var eof=Assert.Single(maps,m=>m.Name=="Legacy with descriptor terminator EOF");
        Assert.Equal(9,original.Modes[17]); Assert.Equal(9,eof.Modes[16]);
        Assert.Equal(0x89,eof.Modes[17]); Assert.Equal(0x89,eof.Modes[31]);
        Assert.NotSame(original.Modes,eof.Modes);
    }

    [Fact]
    public async Task NewMapsDoNotDisplaceTheThreeOriginalIndependentFlagBases()
    {
        var maps=await Maps(Fixture(),true);
        Assert.StartsWith("Easy CD Creator 4",maps[0].Name);
        Assert.StartsWith("Easy CD Creator 5",maps[1].Name);
        Assert.StartsWith("Roxio/Primo variation: gaps 00, system 00, file ends 89, directory policy 0, tablePolicy 0, descriptors 09",maps[2].Name);
        Assert.Contains(maps,m=>m.Modes[22]==0x89&&m.Modes[23]==0x89&&m.Modes[24]==0x89&&m.Modes[25]==0x89&&m.Modes[20]==0x89&&m.Modes[21]==0x89);
    }

    [Fact]
    public async Task BlankForm2SystemMapsRequireEveryCookedSystemByteToBeZero()
    {
        byte[] cooked=Fixture();
        var blank=await Maps(cooked);
        Assert.Contains(blank,m=>m.Modes.Take(16).All(b=>b==0x20));
        cooked[10*2048+123]=0x5a;
        var nonblank=await Maps(cooked,true);
        Assert.DoesNotContain(nonblank,m=>m.Modes.Take(16).Any(b=>(b&32)!=0));
    }

    [Fact]
    public async Task EorOnlyAndPlainMetadataProfilesAreNotSelectedByApplicationName()
    {
        var maps=await Maps(Fixture()); // deliberately unrelated application ID
        var eor=Assert.Single(maps,m=>m.Name=="Zero data with EOR/EOF metadata and file endings");
        Assert.Equal(0,eor.Modes[30]); Assert.Equal(0x81,eor.Modes[31]);
        Assert.Equal(1,eor.Modes[16]); Assert.Equal(0x81,eor.Modes[17]);
        Assert.Equal(0x81,eor.Modes[20]); Assert.Equal(0x81,eor.Modes[21]);
        var plain=Assert.Single(maps,m=>m.Name=="Zero system/descriptors, plain metadata, DATA/EOF files");
        Assert.Equal(0,plain.Modes[16]); Assert.Equal(8,plain.Modes[20]); Assert.Equal(0x88,plain.Modes[31]);
        Assert.Contains(maps,m=>m.Name=="Uniform Form 1 00 with split-tail support"&&m.Modes.All(b=>b==0));
    }

    [Fact]
    public async Task OccupiedDirectoryAndPartialFileMarkersLeaveAllocatedPaddingPlain()
    {
        var maps=await Maps(Fixture());
        Assert.Contains(maps,m=>m.Name.Contains("directory 10")&&m.Modes[20]==0x89&&m.Modes[21]==8);
        Assert.Contains(maps,m=>m.Name.StartsWith("Partial-sector file EOF")&&m.Modes[31]==0x89&&m.Modes[35]==8);
        Assert.Contains(maps,m=>m.Name.StartsWith("End-marked metadata")&&m.Modes[31]==0x89&&m.Modes[35]==0x89);
    }

    [Theory]
    [InlineData(48,40,14,8,14)]
    [InlineData(48,48,14,14,14)]
    [InlineData(48,40,0,0,0)]
    [InlineData(48,0,200,48,48)]
    public void TailCandidatesIncludeWholeBlankRangeWithoutRepeatingIdenticalLengths(int sectors,int volume,int blank,int first,int last)
    {
        var lengths=Iso2BinService.GetXaTailLengths(sectors,volume,blank);
        Assert.Equal(first,lengths[0]); Assert.Equal(last,lengths[^1]);
        Assert.Equal(lengths.Count,lengths.Distinct().Count());
    }

    [Theory]
    [InlineData(18)]
    [InlineData(38)]
    public async Task BufferedDirectoryCandidatesUseRecordCapacityRatherThanDiscIdentity(int free)
    {
        byte[] cooked=Fixture(); Both(cooked,16*2048+166,2048);
        int end=20*2048; while(cooked[end]!=0) end+=cooked[end];
        int stop=21*2048-free;
        while(end+102<=stop){byte[] record=Rec(0,0,false,"F"u8.ToArray());record.CopyTo(cooked,end);end+=record.Length;}
        byte[] last=new byte[stop-end];Rec(0,0,false,"F"u8.ToArray()).CopyTo(last,0);last[0]=(byte)last.Length;last.CopyTo(cooked,end);
        var maps=await Maps(cooked);
        Assert.Contains(maps,m=>m.Name.StartsWith("Buffered directory closing")&&m.Modes[20]==8&&m.Modes[31]==0x89);
        if(free>=34) Assert.Contains(maps,m=>m.Modes[20]==0x89&&m.Modes[31]==0x89);
    }

    [Fact]
    public async Task PostVolumeDataCandidateDoesNotChangeEarlierGaps()
    {
        var maps=await Maps(Fixture());
        var map=Assert.Single(maps,m=>m.Name=="Legacy with DATA post-volume region");
        Assert.Equal(0,map.Modes[19]); Assert.All(map.Modes[40..],b=>Assert.Equal(8,b));
    }

    [Fact]
    public async Task EmptyFileMarkersRequireAnOtherwiseUnclaimedSector()
    {
        byte[] cooked=Fixture();int end=20*2048;while(cooked[end]!=0)end+=cooked[end];
        foreach(int lba in new[]{28,30,20,22,16,48})
        {
            byte[] record=Rec(lba,0,false,Encoding.ASCII.GetBytes($"EMPTY{lba}"));record.CopyTo(cooked,end);end+=record.Length;
        }
        var maps=await Maps(cooked);
        var marked=Assert.Single(maps,m=>m.Name=="Legacy; reserved empty-file sectors 89");
        Assert.Equal(0x89,marked.Modes[28]);Assert.Equal(8,marked.Modes[30]);
        Assert.Equal(8,marked.Modes[22]);Assert.Equal(9,marked.Modes[16]);
        var original=Assert.Single(maps,m=>m.Name.StartsWith("Easy CD Creator 4"));
        Assert.Equal(0,original.Modes[28]);
    }

    [Fact]
    public async Task SmallAlignedFileThresholdLeavesLargeAndPartialFileEndMarkers()
    {
        byte[] cooked=Fixture();Array.Resize(ref cooked,256*2048);Both(cooked,16*2048+80,232);
        AddRecord(cooked,Rec(48,32768,false,"SMALL.BIN"u8.ToArray()));
        AddRecord(cooked,Rec(90,65536,false,"LARGE.BIN"u8.ToArray()));
        var maps=await Maps(cooked);
        Assert.Contains(maps,m=>m.Name.StartsWith("Small aligned file EOF threshold 32768:")&&
            m.Modes[63]==8&&m.Modes[121]==0x89&&m.Modes[31]==0x89);
    }

    [Fact]
    public async Task MetadataAllocationGapMarkersRequireBlankUnclaimedPayloads()
    {
        byte[] cooked=Fixture();AddRecord(cooked,Rec(28,2048,true,"CHILD"u8.ToArray()));
        Rec(28,2048,true,[0]).CopyTo(cooked,28*2048);
        var maps=await Maps(cooked);
        Assert.Contains(maps,m=>m.Name.Contains("blank metadata allocation gaps")&&m.Modes[26]==0x89&&m.Modes[27]==0x89&&m.Modes[30]==8);
        cooked[26*2048]=1;
        var nonblank=await Maps(cooked);
        Assert.DoesNotContain(nonblank,m=>m.Name.Contains("blank metadata allocation gaps"));
    }

    [Fact]
    public async Task HfsStreamRequiresPartitionAndMasterDirectoryGeometry()
    {
        byte[] cooked=Fixture();Array.Resize(ref cooked,256*2048);Both(cooked,16*2048+80,232);
        AddRecord(cooked,Rec(90,3000,false,"SHARED.BIN"u8.ToArray()));
        cooked[0]=(byte)'E';cooked[1]=(byte)'R';BinaryPrimitives.WriteUInt16BigEndian(cooked.AsSpan(2),512);
        int entry=1024;cooked[entry]=(byte)'P';cooked[entry+1]=(byte)'M';
        BinaryPrimitives.WriteUInt32BigEndian(cooked.AsSpan(entry+8),320);
        BinaryPrimitives.WriteUInt32BigEndian(cooked.AsSpan(entry+12),400);
        "Apple_HFS"u8.CopyTo(cooked.AsSpan(entry+48));
        int mdb=80*2048+1024;BinaryPrimitives.WriteUInt16BigEndian(cooked.AsSpan(mdb),0x4244);
        BinaryPrimitives.WriteUInt16BigEndian(cooked.AsSpan(mdb+18),98);
        BinaryPrimitives.WriteUInt32BigEndian(cooked.AsSpan(mdb+20),2048);
        BinaryPrimitives.WriteUInt16BigEndian(cooked.AsSpan(mdb+28),4);
        var maps=await Maps(cooked);
        Assert.Contains(maps,m=>m.Name.EndsWith("classic HFS partition DATA stream")&&m.Modes[80..180].All(b=>b==8)&&m.Modes[31]==0x89);
        cooked[mdb]=0;
        var invalid=await Maps(cooked);
        Assert.DoesNotContain(invalid,m=>m.Name.Contains("classic HFS partition DATA stream"));
    }

    private static void AddRecord(byte[] cooked,byte[] record)
    {
        int end=20*2048;while(cooked[end]!=0)end+=cooked[end];record.CopyTo(cooked,end);
    }

    [Fact]
    public async Task SingleBlankDirectoryPageAndNamespaceClosuresAreSeparateCandidates()
    {
        byte[] cooked=Fixture();
        var child=Rec(26,2048,true,"CHILD"u8.ToArray());
        int end=20*2048; while(cooked[end]!=0) end+=cooked[end]; child.CopyTo(cooked,end);
        Rec(26,2048,true,[0]).CopyTo(cooked,26*2048);
        Rec(20,4096,true,[1]).CopyTo(cooked,26*2048+34);
        var maps=await Maps(cooked);
        var original=Assert.Single(maps,m=>m.Name.StartsWith("Easy CD Creator 4"));
        var oneBlank=Assert.Single(maps,m=>m.Name=="Legacy one-blank-directory-sector closing marker");
        Assert.Equal(8,original.Modes[21]); Assert.Equal(0x89,oneBlank.Modes[21]);
        Assert.Contains(maps,m=>m.Modes[20]==8&&m.Modes[21]==8&&m.Modes[26]==0x89);
    }

    [Fact]
    public void ZeroEdcTailDoesNotRemoveComputedEdcFromForm2SystemSector()
    {
        var buffer=new byte[3*2352];
        Iso2BinService.RebuildXaCandidateBatch(buffer,3,0,2,8,0x20,false,[0x20,8,8]);
        Assert.Equal(0x20,buffer[18]); Assert.Equal(8,buffer[2352+18]); Assert.Equal(0x20,buffer[2*2352+18]);
        uint expected=CdRawSectorCodec.ComputeEdc(buffer.AsSpan(16,2332));
        Assert.NotEqual(0u,expected);
        Assert.Equal(expected,BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(2348,4)));
        Assert.Equal(0u,BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(2*2352+2348,4)));
        buffer=new byte[2352];buffer[24]=1;
        Assert.Throws<InvalidOperationException>(()=>Iso2BinService.RebuildXaCandidateBatch(buffer,1,0,1,8,0x20,true,[0x20]));
    }

    [Theory]
    [InlineData(0x20)]
    [InlineData(0x28)]
    public void BlankForm2ProtectionDeltaIsIndependentOfAddress(byte submode)
    {
        uint Difference(long lba)=>Crc32.Compute(Iso2BinService.BuildXaCandidateSector(lba,new byte[2048],8,false,true))^
            Crc32.Compute(Iso2BinService.BuildXaCandidateSector(lba,new byte[2048],submode,true,true));
        Assert.Equal(Difference(0),Difference(12000));
        Assert.NotEqual(0u,Difference(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThreePartCrcCompositionSupportsATwoSectorClosingRun(bool edc)
    {
        const int count=10;
        var shift=Crc32.CreateShiftOperator(2352);
        uint Prefix(byte mode,int length)
        {
            uint step=Crc32.Compute(Iso2BinService.BuildXaCandidateSector(0,new byte[2048],8,false,true))^
                Crc32.Compute(Iso2BinService.BuildXaCandidateSector(0,new byte[2048],mode,(mode&32)!=0,edc));
            uint value=0,weight=step;for(int i=0;i<length;i++){value^=weight;weight=shift.Apply(weight);}return value;
        }
        uint predicted=Prefix(0x89,count)^Prefix(0x89,count-1)^Prefix(0,count-1)^Prefix(0,2)^Prefix(0x20,2);
        var before=new byte[count*2352];var after=new byte[count*2352];
        for(int i=0;i<count;i++)
        {
            Iso2BinService.BuildXaCandidateSector(i,new byte[2048],8,false,true).CopyTo(before,i*2352);
            byte mode=i==0?(byte)0x89:i>=count-2?(byte)0x20:(byte)0;
            Iso2BinService.BuildXaCandidateSector(i,new byte[2048],mode,(mode&32)!=0,edc).CopyTo(after,i*2352);
        }
        Assert.Equal(predicted,Crc32.Compute(before)^Crc32.Compute(after));
        predicted=Prefix(0,count)^Prefix(0,3)^Prefix(0x20,3)^Prefix(0x20,1)^Prefix(0x89,1);
        for(int i=0;i<count;i++)
        {
            byte mode=i<count-3?(byte)0:i<count-1?(byte)0x20:(byte)0x89;
            Iso2BinService.BuildXaCandidateSector(i,new byte[2048],mode,(mode&32)!=0,edc).CopyTo(after,i*2352);
        }
        Assert.Equal(predicted,Crc32.Compute(before)^Crc32.Compute(after));
    }

    private async Task<Map[]> Maps(byte[] cooked,bool extended=false)
    {
        string path=Path.Combine(root,Guid.NewGuid()+".metadata");
        // Reader fixture only: no sync/parity or candidate BIN is constructed.
        var metadata=new byte[cooked.Length/2048*2352];
        for(int i=0;i<cooked.Length/2048;i++){metadata[i*2352+15]=2;cooked.AsSpan(i*2048,2048).CopyTo(metadata.AsSpan(i*2352+24));}
        await File.WriteAllBytesAsync(path,metadata);
        var method=typeof(Iso2BinService).GetMethod("ReadXaFilesystemProfilesAsync",BindingFlags.Static|BindingFlags.NonPublic)!;
        var task=(Task)method.Invoke(null,[path,cooked.Length/2048,null,CancellationToken.None,extended,false])!;await task;
        return ((IEnumerable)task.GetType().GetProperty("Result")!.GetValue(task)!).Cast<object>()
            .Select(p=>new Map((string)p.GetType().GetProperty("Name")!.GetValue(p)!,
                (byte[])p.GetType().GetProperty("Submodes")!.GetValue(p)!)).ToArray();
    }
    private sealed record Map(string Name,byte[] Modes);
    private static byte[] Fixture()
    {
        var data=new byte[48*2048];int p=16*2048;data[p]=1;"CD001"u8.CopyTo(data.AsSpan(p+1));
        Both(data,p+80,40);Both(data,p+132,4096);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(p+140),22);BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(p+148),24);
        Rec(20,4096,true,[0]).CopyTo(data,p+156);
        Encoding.ASCII.GetBytes("UNRELATED FORMATTER").CopyTo(data,p+574);
        data[17*2048]=255;"CD001"u8.CopyTo(data.AsSpan(17*2048+1));
        int offset=20*2048;
        foreach(var record in new[]{Rec(20,4096,true,[0]),Rec(20,4096,true,[1]),Rec(30,3000,false,"FILE.BIN;1"u8.ToArray()),Rec(34,4096,false,"ALIGNED.BIN;1"u8.ToArray())}){record.CopyTo(data,offset);offset+=record.Length;}
        data[30*2048]=0xa5;
        return data;
    }
    private static byte[] Rec(int start,int bytes,bool directory,byte[] name)
    {
        var r=new byte[(33+name.Length+1)&~1];r[0]=(byte)r.Length;Both(r,2,start);Both(r,10,bytes);r[25]=directory?(byte)2:(byte)0;r[32]=(byte)name.Length;name.CopyTo(r,33);return r;
    }
    private static void Both(byte[] bytes,int at,int value){BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at),value);BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at+4),value);}
}
