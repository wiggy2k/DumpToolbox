using System.Xml.Linq;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinNonzeroDicOriginTests
{
    private sealed class Fixture : IDisposable
    {
        public string Root { get; }=Path.Combine(Path.GetTempPath(),"nonzero-dic-origin-"+Guid.NewGuid().ToString("N"));
        public string Source { get; private set; }="";
        public string Output=>Path.Combine(Root,"converted.bin");
        public string? Sidecar { get; private set; }
        public HashTarget Target { get; private set; }=null!;
        public byte[] Expected { get; private set; }=[];
        public byte[] SourceBytes { get; private set; }=[];
        public string DataPath { get; private set; }="";
        public static async Task<Fixture> Create(bool cooked=true,string fault="match",bool originTarget=false,bool partial=false,bool cue=false,bool mode2Sidecar=false)
        {
            var f=new Fixture();Directory.CreateDirectory(f.Root);const int count=40;f.Expected=new byte[count*2352];
            await File.WriteAllTextAsync(Path.Combine(f.Root,"disc_volDesc.txt"),"========== LBA[000116, 0x00074]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 140\nPath Table Size: 10\nLocation of Occurrence of Path Table: 118\nLength of Directory Record: 34\nLocation of Extent: 120\nData Length: 2048\nFile Flags: 2\nFullPath: /\nFile Identifier: \0\n========== LBA[000118, 0x00076]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 120\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n========== LBA[000120, 0x00078]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: 130\nData Length: 4\nFile Flags: 0\nFullPath: /DATA.BIN\nFile Identifier: DATA.BIN;1\n");
            await File.WriteAllTextAsync(Path.Combine(f.Root,"disc_img.cue"),"FILE \"disc.img\" BINARY\n TRACK 01 AUDIO\n INDEX 01 00:00:00\n TRACK 02 MODE1/2352\n INDEX 01 00:01:25\n");
            var localFrames=new byte[count*2352];var cookedBytes=new byte[count*2048];
            for(int n=0;n<count;n++)
            {
                var payload=Enumerable.Repeat((byte)n,2048).ToArray();payload.CopyTo(cookedBytes,n*2048);
                var frame=new byte[2352];CdRawSectorCodec.InitializeSector(frame,n,mode2Sidecar?(byte)2:(byte)1);
                if(mode2Sidecar){frame[16]=3;frame[17]=4;frame[18]=8;frame[19]=5;frame.AsSpan(16,4).CopyTo(frame.AsSpan(20));}
                payload.CopyTo(frame,mode2Sidecar?24:16);SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);frame.CopyTo(localFrames,n*2352);
                if(originTarget){CdRawSectorCodec.WriteSectorAddress(100+n,frame);SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);}
                frame.CopyTo(f.Expected,n*2352);
            }
            string expected=Path.Combine(f.Root,"expected.bin");await File.WriteAllBytesAsync(expected,f.Expected);
            var h=await new HashCalculationService().CalculateAsync(expected,new());
            string? md5=fault=="no-strong"?null:fault=="md5"?new string('0',32):h.Hashes["MD5"];
            string? sha=fault=="no-strong"?null:fault=="sha1"?new string('0',40):h.Hashes["SHA-1"];
            new XDocument(new XElement("datafile",new XElement("game",new XElement("rom",new XAttribute("name","disc (Track 02).bin"),new XAttribute("size",h.FileLength),new XAttribute("crc",h.Hashes["CRC32"]),
                md5 is null?null:new XAttribute("md5",fault=="conflicting"?new string('0',32):md5),sha is null?null:new XAttribute("sha1",sha))))).Save(Path.Combine(f.Root,"disc.dat"));
            f.Target=new(h.FileLength,Convert.ToUInt32(h.Hashes["CRC32"],16),md5,Sha1:sha);
            var rows=new List<string>();var sidecar=new List<string>();
            for(int n=0;n<(partial?8:count);n++)
            {
                int lba=100+n;var header=new byte[2352];CdRawSectorCodec.InitializeSector(header,lba,1);
                rows.Add($"LBA[{lba}, 0x{lba:x}], MSF[{header[12]:X2}:{header[13]:X2}:{header[14]:X2}], mode 1");
            }
            await File.WriteAllLinesAsync(Path.Combine(f.Root,"disc_EccEdc.txt"),rows);
            if(mode2Sidecar)
            {
                for(int n=0;n<count;n++)sidecar.Add($"LBA[{n}, 0x{n:x}], MSF[00:02:{n:D2}], mode 2 form 1, SubHeader[1](FileNum[03]), [2](ChannelNum[04]), [3](Submode[08]), [4](CodingInfo[05])");
                f.Sidecar=Path.Combine(f.Root,"explicit-xa.txt");await File.WriteAllLinesAsync(f.Sidecar,sidecar);
            }
            f.SourceBytes=cooked?cookedBytes:localFrames;if(fault=="payload")f.SourceBytes[cooked?0:16]^=1;
            f.DataPath=Path.Combine(f.Root,cooked?"source.iso":"source.bin");f.Source=f.DataPath;await File.WriteAllBytesAsync(f.DataPath,f.SourceBytes);await File.WriteAllBytesAsync(f.Output,[9,8,7]);
            if(cue){f.Source=Path.Combine(f.Root,"source.cue");await File.WriteAllTextAsync(f.Source,"FILE \"source.bin\" BINARY\n  TRACK 01 MODE1/2352\n    INDEX 01 00:00:00\n");}
            return f;
        }
        public void Dispose()=>Directory.Delete(Root,true);
    }

    [Theory]
    [InlineData(true,false,false)]
    [InlineData(false,false,false)]
    [InlineData(true,false,true)]
    [InlineData(false,true,false)]
    public async Task OrdinaryFullHashMatchCanPassWithoutApplyingNonzeroOriginLogs(bool cooked,bool cue,bool partial)
    {
        using var f=await Fixture.Create(cooked: cooked,cue:cue,partial:partial);
        var imported=await new DicLogImportService().ImportAsync(f.Root,allowSectorOnly:true);Assert.NotEqual(0,imported.Inspection.BaseLba);
        var messages=new List<string>();var result=await new Iso2BinService().ConvertWithDicLogsAsync(f.Source,f.Output,f.Root,target:f.Target,activity:new Capture(messages));
        Assert.True(result.TargetVerification!.Matched);Assert.Equal(f.Expected,await File.ReadAllBytesAsync(f.Output));Assert.Equal(f.SourceBytes,await File.ReadAllBytesAsync(f.DataPath));
        Assert.Contains(messages,m=>m.Contains("used only for target verification"));Assert.Empty(Directory.GetDirectories(f.Root,"converted.bin.dic-*"));
        if(cue){Assert.Equal(Path.ChangeExtension(f.Output,".cue"),result.OutputCuePath);Assert.Contains("\"converted.bin\"",await File.ReadAllTextAsync(result.OutputCuePath!));}
    }

    [Theory]
    [InlineData("payload",false)]
    [InlineData("md5",false)]
    [InlineData("sha1",false)]
    [InlineData("conflicting",false)]
    [InlineData("no-strong",false)]
    [InlineData("match",true)]
    public async Task UnmatchedOrIncompleteEvidencePreservesExistingOutput(string fault,bool partial)
    {
        using var f=await Fixture.Create(fault:fault,originTarget:partial,partial:partial);
        Exception error=fault=="no-strong"
            ?await Assert.ThrowsAsync<InvalidDataException>(()=>new Iso2BinService().ConvertWithDicLogsAsync(f.Source,f.Output,f.Root,target:f.Target))
            :await Assert.ThrowsAsync<InvalidOperationException>(()=>new Iso2BinService().ConvertWithDicLogsAsync(f.Source,f.Output,f.Root,target:f.Target));
        Assert.Contains(fault=="conflicting"?"disagree on MD5":fault=="no-strong"?"whole-disc hashes cannot verify":"did not match every supplied target hash",error.Message);
        Assert.Equal(new byte[]{9,8,7},await File.ReadAllBytesAsync(f.Output));Assert.Equal(f.SourceBytes,await File.ReadAllBytesAsync(f.DataPath));Assert.Empty(Directory.GetDirectories(f.Root,"converted.bin.dic-*"));
    }

    [Fact]
    public async Task CompleteNativeOriginSequenceCanRecoverOnlyItsVerifiedAddressCandidate()
    {
        using var f=await Fixture.Create(originTarget:true);var messages=new List<string>();
        var result=await new Iso2BinService().ConvertWithDicLogsAsync(f.Source,f.Output,f.Root,target:f.Target,activity:new Capture(messages));
        Assert.True(result.TargetVerification!.Matched);Assert.Equal(f.Expected,await File.ReadAllBytesAsync(f.Output));Assert.Contains(messages,m=>m.Contains("complete native address sequence matches"));
    }

    [Fact]
    public async Task ExplicitModeAndSidecarRemainEffectiveWhenNativeModeCannotDriveTheTrack()
    {
        using var f=await Fixture.Create(mode2Sidecar:true);
        var result=await new Iso2BinService().ConvertWithDicLogsAsync(f.Source,f.Output,f.Root,Iso2BinModeSelection.Mode2Form1,f.Target,f.Sidecar);
        Assert.True(result.TargetVerification!.Matched);Assert.Equal(f.Expected,await File.ReadAllBytesAsync(f.Output));
    }

    private sealed class Capture(List<string> messages):IProgress<string>{public void Report(string message)=>messages.Add(message);}
}
