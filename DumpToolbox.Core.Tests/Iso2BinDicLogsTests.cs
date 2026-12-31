using System.Xml.Linq;
namespace DumpToolbox.Core.Tests;
public sealed class Iso2BinDicLogsTests
{
    [Theory]
    [InlineData(1, false, false)][InlineData(2, false, false)][InlineData(1, true, false)]
    [InlineData(1, false, true)][InlineData(2, true, true)]
    public async Task ExtraRawSectorsDoNotPreventLoggedCaptureRepair(int mode, bool cue, bool wrongSha1)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(mode, "native-order", nativeVersioned: true);
        byte[] expected = File.ReadAllBytes(f.Target); int user = mode == 1 ? 16 : 24;
        var original = new byte[expected.Length + 10 * 2352]; expected.CopyTo(original, 0); original.AsSpan(expected.Length).Fill(0x5a);
        original[16 * 2352 + user + 100] ^= 1;
        string source = Path.Combine(f.Root, "longer.bin"), output = Path.Combine(f.Root, "converted.bin"); File.WriteAllBytes(source, original);
        foreach (var entry in f.Inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0))
            File.AppendAllText(Path.Combine(f.Root, "disc_volDesc.txt"), $"\n========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {entry.ExtentLba}\nData Length: {entry.DataLength}\nFile Flags: 0\nFullPath: {entry.Path}\nFile Identifier: {entry.Path.Split('/').Last()};1\n");
        var h = await new HashCalculationService().CalculateAsync(f.Target, new());
        new XDocument(new XElement("datafile", new XElement("game", new XElement("rom", new XAttribute("name", "disc.bin"), new XAttribute("size", h.FileLength),
            new XAttribute("crc", h.Hashes["CRC32"]), new XAttribute("md5", h.Hashes["MD5"]), new XAttribute("sha1", wrongSha1 ? new string('0', 40) : h.Hashes["SHA-1"]))))).Save(Path.Combine(f.Root, "disc.dat"));
        string input = source;
        if (cue) { input = Path.Combine(f.Root, "source.cue"); File.WriteAllText(input, $"FILE \"longer.bin\" BINARY\n  TRACK 01 MODE{mode}/2352\n    INDEX 01 00:00:00\n"); }
        var messages = new List<string>();
        var result = await new Iso2BinService().ConvertWithDicLogsAsync(input, output, f.Root, activity: new Messages(messages));
        Assert.Equal(!wrongSha1, result.TargetVerification!.Matched); Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(wrongSha1 ? original : expected, File.ReadAllBytes(output));
        Assert.Equal((wrongSha1 ? original.Length : expected.Length) / 2352, result.SectorCount);
        Assert.Contains(messages, s => s.Contains("extra raw sector(s)"));
        Assert.Empty(Directory.GetDirectories(f.Root, "converted.bin.dic-*"));
    }

    [Fact]
    public async Task NativeNoEdcWordingUsesTheXaFormBit()
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "_EccEdc.txt");
        try
        {
            File.WriteAllLines(file,
            [
                "LBA[000000, 0000000], MSF[00:02:00], mode 2 no edc, SubHeader[1](FileNum[00]), [2](ChannelNum[00]), [3](Submode[20])[NoEOF, Form 2], [4](CodingInfo[00])[]",
                "LBA[000001, 0x00001], MSF[00:02:01], mode 2 form 2, SubHeader[1](FileNum[00]), [2](ChannelNum[00]), [3](Submode[00]), [4](CodingInfo[00])",
                "LBA[000002, 0x00002], MSF[00:02:02], mode 2 form 1, SubHeader[1](FileNum[00]), [2](ChannelNum[00]), [3](Submode[20]), [4](CodingInfo[00])"
            ]);
            var info = await new Iso2BinService().InspectXaMetadataAsync(file);
            Assert.Equal(3, info.SectorEntries); Assert.Equal(2, info.Mode2Form2Entries); Assert.Equal(1, info.Mode2Form1Entries);
        }
        finally { File.Delete(file); }
    }
    [Theory]
    [InlineData(false, "match")]
    [InlineData(true, "match")]
    [InlineData(false, "MD5")]
    [InlineData(false, "SHA-1")]
    public async Task ImplicitLogMapCannotSuppressAnOrdinaryWholeHashVerifiedProfile(bool cue, string fault)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(1, "native-order", nativeVersioned: true);
        byte[] target = File.ReadAllBytes(f.Target); int count = target.Length / 2352;
        var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
        var cooked = new byte[count * 2048];
        for (int lba = 0; lba < count; lba++)
        {
            var frame = target.AsSpan(lba * 2352, 2352).ToArray();
            CdRawSectorCodec.WriteSectorAddress(lba, frame);
            SkeletonResurrectionService.ApplyMode1ReservedBytes(frame, mask.AsSpan(2068, 8));
            frame.AsSpan(16, 2048).CopyTo(cooked.AsSpan(lba * 2048));
            frame.CopyTo(target, lba * 2352);
        }
        File.WriteAllBytes(f.Target, target);
        string source = Path.Combine(f.Root, "provided.iso"), output = Path.Combine(f.Root, "converted.bin");
        File.WriteAllBytes(source, cooked);
        foreach (var entry in f.Inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0))
            File.AppendAllText(Path.Combine(f.Root, "disc_volDesc.txt"),
                $"\n========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {entry.ExtentLba}\nData Length: {entry.DataLength}\nFile Flags: 0\nFullPath: {entry.Path}\nFile Identifier: {entry.Path.Split('/').Last()};1\n");
        File.WriteAllLines(Path.Combine(f.Root, "disc_EccEdc.txt"), Enumerable.Range(0, count).Select(lba =>
            $"LBA[{lba:D6}, 0x{lba:x5}], MSF[{(lba+150)/4500:D2}:{(lba+150)/75%60:D2}:{(lba+150)%75:D2}], mode 1"));
        var h = await new HashCalculationService().CalculateAsync(f.Target, new());
        string md5 = fault == "MD5" ? new string('0', 32) : h.Hashes["MD5"];
        string sha = fault == "SHA-1" ? new string('0', 40) : h.Hashes["SHA-1"];
        new XDocument(new XElement("datafile", new XElement("game", new XElement("rom",
            new XAttribute("name", "disc.bin"), new XAttribute("size", h.FileLength),
            new XAttribute("crc", h.Hashes["CRC32"]), new XAttribute("md5", md5), new XAttribute("sha1", sha)))))
            .Save(Path.Combine(f.Root, "disc.dat"));
        var wanted = new HashTarget(h.FileLength, Convert.ToUInt32(h.Hashes["CRC32"], 16), md5, Sha1: sha);
        if (cue)
        {
            source = Path.Combine(f.Root, "provided.cue");
            File.WriteAllText(source, "FILE \"provided.iso\" BINARY\n  TRACK 01 MODE1/2048\n    INDEX 01 00:00:00\n");
        }
        var messages = new List<string>();
        var result = await new Iso2BinService().ConvertWithDicLogsAsync(source, output, f.Root,
            target: wanted, activity: new Messages(messages));
        Assert.Equal(fault == "match", result.TargetVerification!.Matched);
        Assert.Equal(cooked, File.ReadAllBytes(Path.Combine(f.Root, "provided.iso")));
        Assert.Contains(messages, m => m.Contains("Trying ordinary source profiles"));
        if (fault == "match")
        {
            Assert.Equal(target, File.ReadAllBytes(output));
            Assert.Contains(messages, m => m.Contains("no logged reconstruction was needed"));
            if (cue) Assert.Contains("converted.bin", File.ReadAllText(result.OutputCuePath!));
        }
    }
    [Theory]
    [InlineData(false, "match")][InlineData(true, "match")]
    [InlineData(false, "payload")][InlineData(true, "payload")]
    [InlineData(false, "md5")][InlineData(false, "sha1")]
    [InlineData(false, "conflicting-log")]
    public async Task InferredLogLengthCannotBlockAnExactSourceOrAuthorizeAnUnmatchedRepair(bool cooked, string fault)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(1, "native-order", nativeVersioned: true);
        byte[] target = File.ReadAllBytes(f.Target);
        for (int lba = 0; lba < target.Length / 2352; lba++)
        {
            CdRawSectorCodec.WriteSectorAddress(lba, target.AsSpan(lba * 2352, 2352));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(lba * 2352, 2352));
        }
        File.WriteAllBytes(f.Target, target);
        var h = await new HashCalculationService().CalculateAsync(f.Target, new());
        string md5 = fault == "md5" ? new string('0', 32) : h.Hashes["MD5"];
        string sha = fault == "sha1" ? new string('0', 40) : h.Hashes["SHA-1"];
        string log = Path.Combine(f.Root, "disc_volDesc.txt");
        File.WriteAllText(log, File.ReadAllText(log).Replace("Volume Space Size: 100", "Volume Space Size: 200"));
        foreach (var entry in f.Inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0))
            File.AppendAllText(log, $"\n========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {entry.ExtentLba}\nData Length: {entry.DataLength}\nFile Flags: 0\nFullPath: {entry.Path}\nFile Identifier: {entry.Path.Split('/').Last()};1\n");
        new XDocument(new XElement("datafile", new XElement("game", new XElement("rom",
            new XAttribute("name", "disc.bin"), new XAttribute("size", h.FileLength),
            new XAttribute("crc", h.Hashes["CRC32"]), new XAttribute("md5", fault == "conflicting-log" ? new string('0', 32) : md5),
            new XAttribute("sha1", sha))))).Save(Path.Combine(f.Root, "disc.dat"));
        byte[] original = target.ToArray();
        if (fault == "payload") original[80 * 2352 + 16] ^= 1;
        if (cooked)
        {
            var iso = new byte[original.Length / 2352 * 2048];
            for (int n = 0; n < original.Length / 2352; n++) original.AsSpan(n * 2352 + 16, 2048).CopyTo(iso.AsSpan(n * 2048));
            original = iso;
        }
        string source = Path.Combine(f.Root, cooked ? "source.iso" : "source.bin"), output = Path.Combine(f.Root, "converted.bin");
        File.WriteAllBytes(source, original); File.WriteAllBytes(output, [9, 8, 7]);
        var supplied = new HashTarget(h.FileLength, Convert.ToUInt32(h.Hashes["CRC32"], 16), md5, Sha1: sha);
        var messages = new List<string>();
        if (fault == "match")
        {
            var result = await new Iso2BinService().ConvertWithDicLogsAsync(source, output, f.Root, target: supplied, activity: new Messages(messages));
            Assert.True(result.TargetVerification!.Matched); Assert.Equal(target, File.ReadAllBytes(output));
            Assert.Contains(messages, s => s.Contains("no logged reconstruction was needed"));
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new Iso2BinService().ConvertWithDicLogsAsync(source, output, f.Root, target: supplied));
            Assert.Contains(fault == "conflicting-log" ? "disagree on MD5" : "did not match every supplied target hash", error.Message);
            Assert.Equal(new byte[] { 9, 8, 7 }, File.ReadAllBytes(output));
        }
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Empty(Directory.GetDirectories(f.Root, "converted.bin.dic-*"));
    }

    [Theory][InlineData(1,false,false,false)][InlineData(2,false,false,false)][InlineData(1,true,false,false)]
    [InlineData(1,false,true,false)][InlineData(2,false,true,false)][InlineData(1,false,false,true)]
    public async Task NativeCapturesRepairSourceOnlyWhenAllTargetHashesMatch(int mode,bool wrongHash,bool cooked,bool cue)
    {
        using var f=await DicKnownEmptyAaRecoveryTests.Fixture.Create(mode,"native-order",nativeVersioned:true);
        string source=Path.Combine(f.Root,cooked?"provided.iso":"provided.bin"),output=Path.Combine(f.Root,"converted.bin");
        byte[] original=File.ReadAllBytes(f.Target);int user=mode==1?16:24;
        if(cooked){original[90*2352+14]^=1;File.WriteAllBytes(f.Target,original);var payload=new byte[original.Length/2352*2048];for(int n=0;n<original.Length/2352;n++)original.AsSpan(n*2352+user,2048).CopyTo(payload.AsSpan(n*2048));original=payload;original[16*2048+100]^=1;}
        else original[16*2352+user+100]^=1;File.WriteAllBytes(source,original);
        var h=await new HashCalculationService().CalculateAsync(f.Target,new());
        foreach(var entry in f.Inspection.Entries.Where(e=>!e.IsSpecial&&e.DataLength>0))
            File.AppendAllText(Path.Combine(f.Root,"disc_volDesc.txt"),$"\n========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {entry.ExtentLba}\nData Length: {entry.DataLength}\nFile Flags: 0\nFullPath: {entry.Path}\nFile Identifier: {entry.Path.Split('/').Last()};1\n");
        new XDocument(new XElement("datafile",new XElement("game",new XElement("rom",new XAttribute("name","disc.bin"),new XAttribute("size",h.FileLength),new XAttribute("crc",h.Hashes["CRC32"]),new XAttribute("md5",wrongHash?new string('0',32):h.Hashes["MD5"]),new XAttribute("sha1",h.Hashes["SHA-1"]))))).Save(Path.Combine(f.Root,"disc.dat"));
        string input=source;
        if(cue){input=Path.Combine(f.Root,"provided.cue");File.WriteAllText(input,"FILE \"provided.bin\" BINARY\n  TRACK 01 MODE1/2352\n    INDEX 01 00:00:00\n");}
        var messages=new List<string>();
        var result=await new Iso2BinService().ConvertWithDicLogsAsync(input,output,f.Root,mode==2&&cooked?Iso2BinModeSelection.Mode2Form1:Iso2BinModeSelection.Auto,activity:new Messages(messages));
        Assert.Equal(!wrongHash,result.TargetVerification!.Matched);
        Assert.Equal(original,File.ReadAllBytes(source));
        Assert.Equal(wrongHash?original:File.ReadAllBytes(f.Target),File.ReadAllBytes(output));
        Assert.Empty(Directory.GetDirectories(f.Root,"converted.bin.dic-*"));
        if(cue){Assert.NotNull(result.OutputCuePath);Assert.Contains("converted.bin",File.ReadAllText(result.OutputCuePath!));}
        if(wrongHash)Assert.Contains(messages,s=>s.StartsWith("DIC LOGS: Testing shared DIC rebuilding rules",StringComparison.Ordinal));
        if(wrongHash){var before=File.ReadAllBytes(output);await Assert.ThrowsAsync<InvalidOperationException>(()=>new Iso2BinService().ConvertWithDicLogsAsync(input,output,f.Root,target:new(h.FileLength,Convert.ToUInt32(h.Hashes["CRC32"],16),h.Hashes["MD5"],Sha1:h.Hashes["SHA-1"])));Assert.Equal(before,File.ReadAllBytes(output));}
    }
    private sealed class Messages(List<string> messages):IProgress<string>{public void Report(string s)=>messages.Add(s);}

    [Theory]
    [InlineData(true,false,false)]
    [InlineData(false,false,false)]
    [InlineData(true,true,false)]
    [InlineData(true,false,true)]
    public async Task CookedForm2MapUsesOnlyWholeTargetVerifiedProfiles(bool edc,bool wrongMd5,bool lostPayload)
    {
        using var f=await DicKnownEmptyAaRecoveryTests.Fixture.Create(2,"native-order",nativeVersioned:true);
        byte[] target=File.ReadAllBytes(f.Target);int sectors=target.Length/2352;
        // The shared fixture also carries an unrelated damaged address at LBA 90.
        // This test supplies a canonical native address map and isolates Form 2 loss.
        for(int lba=0;lba<sectors;lba++){
            CdRawSectorCodec.WriteSectorAddress(lba,target.AsSpan(lba*2352,2352));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(lba*2352,2352));
        }
        for(int lba=sectors-2;lba<sectors;lba++){
            var payload=new byte[2324];if(lostPayload&&lba==sectors-1)payload[2300]=0x5a;
            SkeletonResurrectionService.BuildMode2Form2Sector(lba,payload,0,0,0x20,0,target.AsSpan(lba*2352,2352),generateEdc:edc);
        }
        File.WriteAllBytes(f.Target,target);
        byte[] cooked=new byte[sectors*2048];for(int lba=0;lba<sectors;lba++)target.AsSpan(lba*2352+24,2048).CopyTo(cooked.AsSpan(lba*2048));
        string source=Path.Combine(f.Root,"provided.iso"),output=Path.Combine(f.Root,"converted.bin");File.WriteAllBytes(source,cooked);
        var lines=Enumerable.Range(0,sectors).Select(lba=>$"LBA[{lba:D6}, 0x{lba:x5}], MSF[{(lba+150)/4500:D2}:{(lba+150)/75%60:D2}:{(lba+150)%75:D2}], mode 2{(!edc&&lba>=sectors-2?" no edc":" form "+(lba>=sectors-2?2:1))}, SubHeader[1](FileNum[00]), [2](ChannelNum[00]), [3](Submode[{target[lba*2352+18]:X2}]), [4](CodingInfo[00])");
        File.WriteAllLines(Path.Combine(f.Root,"disc_EccEdc.txt"),lines);
        foreach(var entry in f.Inspection.Entries.Where(e=>!e.IsSpecial&&e.DataLength>0))
            File.AppendAllText(Path.Combine(f.Root,"disc_volDesc.txt"),$"\n========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {entry.ExtentLba}\nData Length: {entry.DataLength}\nFile Flags: 0\nFullPath: {entry.Path}\nFile Identifier: {entry.Path.Split('/').Last()};1\n");
        var wanted=await new HashCalculationService().CalculateAsync(f.Target,new());
        new XDocument(new XElement("datafile",new XElement("game",new XElement("rom",new XAttribute("name","disc.bin"),new XAttribute("size",wanted.FileLength),new XAttribute("crc",wanted.Hashes["CRC32"]),new XAttribute("md5",wrongMd5?new string('0',32):wanted.Hashes["MD5"]),new XAttribute("sha1",wanted.Hashes["SHA-1"]))))).Save(Path.Combine(f.Root,"disc.dat"));
        var messages=new List<string>();var result=await new Iso2BinService().ConvertWithDicLogsAsync(source,output,f.Root,activity:new Messages(messages));
        bool expected=!wrongMd5&&!lostPayload;
        if(expected){
            var actual=File.ReadAllBytes(output);
            var differences=Enumerable.Range(0,sectors).Where(lba=>!actual.AsSpan(lba*2352,2352).SequenceEqual(target.AsSpan(lba*2352,2352))).ToArray();
            messages.Insert(0,"DIFFERING SECTORS: "+string.Join(",",differences));
            foreach(int lba in differences.Take(3))messages.Insert(1,$"LBA {lba}: target {Convert.ToHexString(target,lba*2352,32)}; actual {Convert.ToHexString(actual,lba*2352,32)}");
            Assert.True(result.TargetVerification!.Matched,string.Join(Environment.NewLine,messages));
        }else Assert.False(result.TargetVerification!.Matched);
        Assert.Equal(cooked,File.ReadAllBytes(source));Assert.Contains(messages,m=>m.Contains("Trying logged raw framing"));
        if(expected)Assert.Equal(target,File.ReadAllBytes(output));else Assert.NotEqual(target,File.ReadAllBytes(output));
    }
}
