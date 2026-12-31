using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicNativeXaTailTests
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (string profile in new[] { "island", "residue", "single", "toast" })
        foreach (string test in new[] { "direct", "shared", "md5-only", "sha1-only", "md5", "sha1", "crc", "no-strong", "bad-hash", "size", "base", "kind", "writer", "no-pvd", "no-witness", "witness-gap", "witness-bytes", "capture", "partial", "zero", "raw-override", "no-edc", "qfault", "fill", "ecc", "block", "reserved", "live", "header", "xa", "nonzero", "cancel" })
            yield return [profile, test];
        foreach (string test in new[] { "source-bytes", "source-length", "outside", "generated", "image-source", "missing", "overlap", "source-end", "noncontiguous", "extra-island", "first-island" }) yield return ["island", test];
        foreach (string test in new[] { "source-bytes", "source-length", "outside", "generated", "image-source", "missing", "overlap", "extra-island", "first-island" }) yield return ["single", test];
        yield return ["island", "retained-capture"];
    }

    [Theory] [MemberData(nameof(Cases))]
    public async Task NativeTailRecipesRequireEveryHashExplicitEvidenceAndSafeBytes(string profile, string test)
    {
        using var f = new Fixture(profile != "residue", test == "noncontiguous", test == "retained-capture", layout: profile == "toast" ? "toast" : profile == "single" ? "single" : "island"); await f.Prepare();
        var i = f.Inspection; var matches = new Dictionary<string, SkeletonSourceMatch>(f.Matches);
        if (test == "md5-only") i = i with { ExpectedImageSha1 = null };
        if (test == "sha1-only") i = i with { ExpectedImageMd5 = null };
        if (test == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (test == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (test == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
        if (test == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (test == "bad-hash") i = i with { ExpectedImageSha1 = "not a SHA1" };
        if (test == "size") i = i with { SectorCount = i.SectorCount + 1 };
        if (test == "base") i = i with { BaseLba = 1 };
        if (test == "kind") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        if (test == "writer") f.ChangePvd();
        if (test == "no-pvd") i = i with { CompanionPaths = [] };
        if (test == "no-witness") i = i with { DicNativePostVolumeXaHeaders = new Dictionary<long, byte[]>() };
        if (test is "witness-gap" or "witness-bytes")
        {
            var copy = i.DicNativePostVolumeXaHeaders.ToDictionary(p => p.Key, p => p.Value.ToArray());
            if (test == "witness-gap") copy.Remove(f.Volume); else copy[f.Destination][18] ^= 1;
            i = i with { DicNativePostVolumeXaHeaders = copy };
        }
        if (test == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { f.Destination } };
        if (test == "retained-capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { f.Destination } };
        if (test == "partial") f.CapturePartial();
        if (test == "zero") i = i with { DicExactZeroSectorLbas = new HashSet<long> { f.Destination } };
        if (test == "raw-override") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [f.Destination] = f.Frame(f.Destination) } };
        if (test == "no-edc") i = i with { NoEdcLbas = new HashSet<long> { f.Destination } };
        if (test == "qfault") i = i with { DicMode2Form1QFaultLbas = new HashSet<long> { f.Destination } };
        if (test == "fill") i = i with { DicLoggedFill55ExceptHeaderLbas = new HashSet<long> { f.Destination } };
        if (test == "ecc") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { f.Destination } };
        if (test == "block") i = i with { DicBlockIndicatorLbas = new HashSet<long> { f.Destination } };
        if (test == "reserved") i = i with { DicMode1ReservedOverrides = new Dictionary<long, byte[]> { [f.Destination] = new byte[8] } };
        if (test == "live") i = i with { Entries = i.Entries.Append(new("/live", (uint)f.Destination, 1, null, null)).ToArray() };
        if (test == "header") f.ChangeFrame(f.Destination, b => b[12] ^= 1);
        if (test == "xa") f.ChangeFrame(f.Destination, b => { b[18] ^= 1; b[22] ^= 1; SkeletonResurrectionService.RebuildForm1ProtectionFields(b); });
        if (test == "nonzero") f.ChangeFrame(f.Destination, b => { b[24] = 1; SkeletonResurrectionService.RebuildForm1ProtectionFields(b); });
        if (test is "extra-island" or "first-island")
        {
            long lba = test == "extra-island" ? f.Destination + 3 : f.Volume;
            f.ChangeFrame(lba, b => { b[18] = b[22] = 8; SkeletonResurrectionService.RebuildForm1ProtectionFields(b); });
            var copy = i.DicNativePostVolumeXaHeaders.ToDictionary(p => p.Key, p => p.Value.ToArray()); copy[lba] = f.Frame(lba)[..24];
            i = i with { DicNativePostVolumeXaHeaders = copy };
        }
        var m = matches[f.Entry.Path];
        if (test == "source-bytes") { using var file = File.OpenWrite(m.SourcePath); file.Position = f.SourceOffset; file.WriteByte(0); }
        if (test == "source-length") { using var file = File.OpenWrite(m.SourcePath); file.SetLength(file.Length - 1); }
        if (test == "outside") { string path = Path.Combine(f.Root, "outside.bin"); File.Copy(m.SourcePath, path); matches[f.Entry.Path] = m with { SourcePath = path }; }
        if (test == "generated") matches[f.Entry.Path] = m with { GeneratedPayload = [1] };
        if (test == "image-source") matches[f.Entry.Path] = m with { SourceImageLba = 0 };
        if (test == "missing") matches.Remove(f.Entry.Path);
        if (test == "overlap") i = i with { Entries = i.Entries.Append(f.Entry with { Path = "/other" }).ToArray() };
        if (test == "source-end")
        {
            long size = f.SourceOffset + 2048; using (var file = File.OpenWrite(m.SourcePath)) file.SetLength(size);
            var shorter = f.Entry with { DataLength = size }; i = i with { Entries = [shorter] }; matches[shorter.Path] = m with { Entry = shorter };
        }
        byte[] original = File.ReadAllBytes(f.Image); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var service = new DicPostVolumeReplayRecoveryService(); var messages = new List<string>(); using var stop = new CancellationTokenSource();
        var progress = new Inline(s => { messages.Add(s); if (test == "cancel" && s.StartsWith("NATIVE XA TAIL:")) stop.Cancel(); });
        bool success = test is "direct" or "shared" or "md5-only" or "sha1-only" or "retained-capture";
        if (test == "shared")
        {
            bool? result = await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 1, 0, baseline.FileLength), matches,
                profile == "residue" ? "" : f.Sources, new(false, 0, 0, 0, "no Joliet", []), false, baseline, progress);
            Assert.True(result, string.Join(" | ", messages)); Assert.DoesNotContain(messages, s => s.StartsWith("UNIFORM TAIL: Testing"));
        }
        else if (test == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverNativeTailAsync(i, f.Image, matches, f.Sources, baseline, progress, stop.Token));
        else
        {
            Assert.Equal(success, await service.TryRecoverNativeTailAsync(i, f.Image, matches, f.Sources, baseline, progress) is not null);
            if (success) { Assert.Equal(1, service.NativeTailCrcCandidates); Assert.Equal(1, service.NativeTailMaterializations); Assert.InRange(service.NativeTailScreens, 1, profile == "residue" ? 512 : 8192); }
            if (test is "md5" or "sha1") Assert.Equal(1, service.NativeTailMaterializations);
        }
        Assert.Equal(success ? File.ReadAllBytes(f.Target) : original, File.ReadAllBytes(f.Image));
        if (success) Assert.Contains(messages, s => s.Contains(profile == "toast" ? "Toast terminal XA08 block" : profile == "residue" ? "computed empty Mode 1 EDC residue" : "native XA island"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.poweriso-candidate")); using var released = File.OpenWrite(m.SourcePath);
    }

    [Theory]
    [InlineData("valid")][InlineData("file")][InlineData("channel")][InlineData("submode")][InlineData("coding")]
    [InlineData("msf")][InlineData("no-edc")][InlineData("form2")][InlineData("truncated")][InlineData("shifted")][InlineData("malformed")]
    public async Task NativeWitnessCannotComeFromParserDefaultsOrIncompleteRows(string fault)
    {
        using var f = new Fixture(false, false); await f.Prepare();
        string[] lines = File.ReadAllLines(f.Ecc); int slot = (int)f.Volume + 1;
        if (fault == "file") lines[slot] = lines[slot].Replace("FileNum[00]", "FileNum[]");
        if (fault == "channel") lines[slot] = lines[slot].Replace("ChannelNum[00]", "ChannelNum[]");
        if (fault == "submode") lines[slot] = lines[slot].Replace("Submode[00]", "Submode[]");
        if (fault == "coding") lines[slot] = lines[slot].Replace("CodingInfo[00]", "CodingInfo[]");
        if (fault == "msf") lines[slot] = System.Text.RegularExpressions.Regex.Replace(lines[slot], @"MSF\[[^\]]+\]", "MSF[??]");
        if (fault == "no-edc") lines[slot] = lines[slot].Replace("mode 2 form 1", "mode 2 no edc");
        if (fault == "form2") lines[slot] = lines[slot].Replace("Submode[00]", "Submode[20]");
        if (fault == "truncated") lines = lines[..^1];
        if (fault == "shifted") lines[slot] = lines[slot].Replace($"LBA[{slot:D6},", $"LBA[{slot + 1:D6},");
        if (fault == "malformed") lines[slot] = "LBA[broken sector record";
        File.WriteAllLines(f.Ecc, lines); var result = f.ReadWitness();
        Assert.Equal(fault == "valid" ? f.Count - f.Volume : 0, result.Count);
        if (fault == "valid") foreach (var p in result) Assert.Equal(f.Frame(p.Key)[..24], p.Value);
    }

    public static IEnumerable<object[]> Combinations()
    {
        foreach (string layout in new[] { "island", "start", "terminal", "form2", "form2-noedc" })
        foreach (string test in new[] { "direct", "shared", "md5", "sha1" }) yield return [layout, test];
        foreach (string layout in new[] { "single", "single-start", "single-form2", "single-form2-noedc" })
        foreach (string test in new[] { "direct", "shared", "md5", "sha1" }) yield return [layout, test];
        foreach (string test in new[] { "crc", "meta-capture", "meta-partial", "meta-live", "meta-primary", "meta-budget", "noncontiguous", "cancel" }) yield return ["island", test];
        foreach (string test in new[] { "crc", "meta-capture", "meta-partial", "meta-live", "meta-primary", "meta-budget", "cancel" }) yield return ["single", test];
        foreach (string test in new[] { "extra-payload", "edc", "captured-padding" }) yield return ["form2", test];
        foreach (string test in new[] { "extra-payload", "edc", "captured-padding" }) yield return ["single-form2", test];
        yield return ["form2-noedc", "captured-padding"];
        yield return ["single-form2-noedc", "captured-padding"];
    }

    [Theory] [MemberData(nameof(Combinations))]
    public async Task UniformDirectoryXaNumberComposesWithNativeTailWithoutNamingPermutations(string layout, string test)
    {
        using var f = new Fixture(true, test == "noncontiguous", layout: layout, supplementary: true); await f.Prepare();
        var i = f.Inspection;
        if (test == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (test == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (test == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
        if (test == "meta-capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 27 } };
        if (test == "meta-partial") f.CapturePartial(27);
        if (test == "meta-live") i = i with { Entries = i.Entries.Append(new("/live", 27, 1, null, null)).ToArray() };
        if (test == "meta-primary") { f.ChangePrimaryRoot(); i = await f.RefreshExpected(i); }
        if (test == "meta-budget") { f.ChangeSupplementarySize(); i = await f.RefreshExpected(i); }
        if (test == "extra-payload")
        {
            f.ChangeBothForm2Payload(); i = await f.RefreshExpected(i);
        }
        if (test == "edc") f.ChangeFrame(f.Count - 1, b => b[2348] ^= 1);
        if (test == "captured-padding") i = i with { DicExactMainInfoLbas = new HashSet<long>(Enumerable.Range(11, 3).Select(n => f.Volume + n)) };
        byte[] original = File.ReadAllBytes(f.Image); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var service = new DicPostVolumeReplayRecoveryService(); var messages = new List<string>(); using var stop = new CancellationTokenSource();
        var progress = new Inline(s => { messages.Add(s); if (test == "cancel" && s.StartsWith("NATIVE XA TAIL:")) stop.Cancel(); });
        bool success = test is "direct" or "shared" or "captured-padding";
        if (test == "shared") Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 1, 0, baseline.FileLength), f.Matches, f.Sources,
            new(false, 0, 0, 0, "fixed names", []), false, baseline, progress));
        else if (test == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverNativeTailAsync(i, f.Image, f.Matches, f.Sources, baseline, progress, stop.Token));
        else
        {
            Assert.Equal(success, await service.TryRecoverNativeTailAsync(i, f.Image, f.Matches, f.Sources, baseline, progress) is not null);
            if (success) { Assert.Equal(1, service.NativeTailCrcCandidates); Assert.Equal(1, service.NativeTailMaterializations); }
            if (test is "md5" or "sha1") Assert.Equal(1, service.NativeTailMaterializations);
        }
        Assert.Equal(success ? File.ReadAllBytes(f.Target) : original, File.ReadAllBytes(f.Image));
        if (success)
        {
            Assert.Contains(messages, s => s.Contains("shared supplementary XA number 25"));
            Assert.DoesNotContain(messages, s => s.StartsWith("UNIFORM TAIL: Testing"));
        }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task SingleNativeIslandCanReplayTheLastCompleteBlockOfAnOrdinaryFile(bool supplementary)
    {
        using var f = new Fixture(true, false, layout: "single-start", supplementary: supplementary, sourceBlocks: 8); await f.Prepare();
        var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var service = new DicPostVolumeReplayRecoveryService();
        Assert.NotNull(await service.TryRecoverNativeTailAsync(f.Inspection, f.Image, f.Matches, f.Sources, baseline));
        Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
        Assert.Equal(1, service.NativeTailCrcCandidates); Assert.Equal(1, service.NativeTailMaterializations);
    }

    [Theory]
    [InlineData("direct")][InlineData("shared")][InlineData("far")]
    [InlineData("md5")][InlineData("sha1")][InlineData("meta-capture")]
    [InlineData("meta-partial")][InlineData("source-bytes")][InlineData("different-root-numbers")]
    public async Task TerminalXaZeroBlockCanComposeWithOnlyTheRootXaPair(string fault)
    {
        using var f=new Fixture(false,false,supplementary:true,volumeOverride:fault=="far"?10000:null);await f.Prepare();
        var target=File.ReadAllBytes(f.Image);byte[] data=File.ReadAllBytes(f.Matches[f.Entry.Path].SourcePath);
        SkeletonResurrectionService.BuildMode2Form1Sector(f.Count-1,data.AsSpan((int)f.SourceOffset,2048),0,0,0,0,target.AsSpan((int)(f.Count-1)*2352,2352));
        var directory=target.AsSpan(27*2352,2352).ToArray();int at=24;
        for(int n=0;n<2;n++){int length=directory[at];directory[at+length-14+8]=37;at+=length;}
        SkeletonResurrectionService.RebuildForm1ProtectionFields(directory);directory.CopyTo(target,27*2352);File.WriteAllBytes(f.Target,target);
        var i=await f.RefreshExpected(f.Inspection);
        if(fault=="md5")i=i with{ExpectedImageMd5=new string('0',32)};
        if(fault=="sha1")i=i with{ExpectedImageSha1=new string('0',40)};
        if(fault=="meta-capture")i=i with{DicExactMainInfoLbas=new HashSet<long>{27}};
        if(fault=="meta-partial")f.CapturePartial(27);
        if(fault=="source-bytes"){using var source=File.OpenWrite(f.Matches[f.Entry.Path].SourcePath);source.Position=f.SourceOffset;source.WriteByte(0);}
        if(fault=="different-root-numbers")f.ChangeFrame(27,b=>{int n=b[24];b[24+n+n-14+8]=12;SkeletonResurrectionService.RebuildForm1ProtectionFields(b);});
        byte[] before=File.ReadAllBytes(f.Image);var baseline=await new HashCalculationService().CalculateAsync(f.Image,new());
        var service=new DicPostVolumeReplayRecoveryService();var messages=new List<string>();var progress=new Inline(messages.Add);
        bool expected=fault is "direct" or "shared" or "far";
        if(fault=="shared")Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i,new(f.Image,1,0,baseline.FileLength),f.Matches,f.Sources,new(false,0,0,0,"fixed names",[]),false,baseline,progress));
        else Assert.Equal(expected,await service.TryRecoverNativeTailAsync(i,f.Image,f.Matches,f.Sources,baseline,progress) is not null);
        Assert.Equal(expected?target:before,File.ReadAllBytes(f.Image));
        if(expected){Assert.Contains(messages,s=>s.Contains("terminal XA0 block")&&s.Contains("(2 field(s))"));Assert.DoesNotContain(messages,s=>s.StartsWith("UNIFORM TAIL: Testing"));}
    }

    private sealed class Fixture(bool island, bool noncontiguous, bool firstSourceBlockZero = false, string layout = "island", bool supplementary = false, int sourceBlocks = 32, int? volumeOverride = null) : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dic-native-xa-tail-" + Guid.NewGuid().ToString("N"));
        public string Sources => Path.Combine(Root, "files"); public string Image => Path.Combine(Root, "baseline.bin"); public string Target => Path.Combine(Root, "target.bin");
        private string Main => Path.Combine(Root, "disc_mainInfo.txt"); private string Log => Path.Combine(Root, "disc_volDesc.txt"); public string Ecc => Path.Combine(Root, "disc_EccEdc.txt");
        public long Volume => volumeOverride ?? (island ? 1500 : 64); public long Count => Volume + (layout == "toast" ? 151 : 14);
        public long Destination => layout == "toast" ? Count - 1 : Volume + (!island ? 5 : layout is "start" or "single-start" ? 0 : layout == "terminal" ? 12 : 7);
        private int Blocks => layout == "toast" || layout.StartsWith("single", StringComparison.Ordinal) ? 1 : 2;
        private bool Form2 => layout.Contains("form2", StringComparison.Ordinal);
        private bool NoEdc => layout.EndsWith("noedc", StringComparison.Ordinal);
        public long SourceOffset => 7 * 2048; public SkeletonContentEntry Entry { get; } = new("/DATA.BIN", layout == "toast" ? 1000u : island ? 200u : 30u, sourceBlocks * 2048, null, null);
        public Dictionary<string, SkeletonSourceMatch> Matches { get; } = new(); public SkeletonInspectionResult Inspection { get; private set; } = null!;
        private static readonly ConcurrentDictionary<(bool Island, bool Toast, long Volume), byte[]> Blank = new(); private byte[] pvd = null!; private byte[]? svd;
        public async Task Prepare()
        {
            Directory.CreateDirectory(Sources); byte[] baseline = Blank.GetOrAdd((island, layout == "toast", Volume), _ => { var b = new byte[Count * 2352]; for (int n = 0; n < Count; n++) Build(n, new byte[2048], b.AsSpan(n * 2352, 2352), n < Volume || layout == "toast" ? (byte)8 : (byte)0); return b; }).ToArray();
            pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1; "CD-RTOS CD-BRIDGE"u8.CopyTo(pvd.AsSpan(8)); Both(pvd.AsSpan(80), (uint)Volume); Both(pvd.AsSpan(132), 10); pvd[129] = pvd[130] = 8;
            if (layout == "toast") { pvd.AsSpan(8, 32).Clear(); "APPLE COMPUTER, INC., TYPE: 0002"u8.CopyTo(pvd.AsSpan(8)); "TOAST ISO 9660 BUILDER COPYRIGHT (C) 1997 ADAPTEC, INC. - HAVE A NICE DAY"u8.CopyTo(pvd.AsSpan(574)); }
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 19); BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), 20); DicJolietPrimaryExtentTests.Record(pvd.AsSpan(156), 24, 2048, true, [0]); Build(16, pvd, baseline.AsSpan(16 * 2352, 2352), 8);
            var source = new byte[Entry.DataLength]; new Random(615).NextBytes(source); source[SourceOffset] = 97;
            if (firstSourceBlockZero) source.AsSpan((int)SourceOffset, 2048).Clear();
            string path = Path.Combine(Sources, "Data.bin"); File.WriteAllBytes(path, source); Matches[Entry.Path] = new(Entry, path, "", false, "ISO9660 exact relative path+filename+size", "Data.bin");
            for (int n = 0; n < sourceBlocks; n++) Build(Entry.ExtentLba + n, source.AsSpan(n * 2048, 2048).ToArray(), baseline.AsSpan(((int)Entry.ExtentLba + n) * 2352, 2352), 8);
            if (island) for (int n = 0; n < Blocks; n++) Build(Destination + n, new byte[2048], baseline.AsSpan((int)(Destination + n) * 2352, 2352), layout == "terminal" ? (byte)0 : (byte)8);
            if (Form2) for (int n = 11; n < 14; n++)
                SkeletonResurrectionService.BuildMode2Form2Sector(Volume + n, new byte[2324], 0, 0, 32, 0, baseline.AsSpan((int)(Volume + n) * 2352, 2352), generateEdc: !NoEdc);
            if (supplementary)
            {
                svd = pvd.ToArray(); svd[0] = 2; "%/E"u8.CopyTo(svd.AsSpan(88)); Both(svd.AsSpan(158), 27);
                Build(17, svd, baseline.AsSpan(17 * 2352, 2352), 8); Build(27, SupplementaryRoot(11), baseline.AsSpan(27 * 2352, 2352), 8);
            }
            var expected = baseline.ToArray();
            if (island) for (int n = 0; n < Blocks; n++) Build(Destination + n, source.AsSpan((int)SourceOffset + (n == 1 && noncontiguous ? 4096 : n * 2048), 2048).ToArray(), expected.AsSpan((int)(Destination + n) * 2352, 2352), layout == "terminal" ? (byte)0 : (byte)8);
            else
            {
                var emptyMode1 = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(Destination, new byte[2048], emptyMode1);
                var payload = new byte[2048]; emptyMode1.AsSpan(2064, 4).CopyTo(payload.AsSpan(2040)); Build(Destination, payload, expected.AsSpan((int)Destination * 2352, 2352), 0);
            }
            if (supplementary) Build(27, SupplementaryRoot(37), expected.AsSpan(27 * 2352, 2352), 8);
            File.WriteAllBytes(Image, baseline); File.WriteAllBytes(Target, expected); WritePvdLogs();
            var text = new StringBuilder(); for (int n = 0; n < Count; n++)
            {
                int at = n * 2352; bool f2 = (baseline[at + 18] & 32) != 0;
                string mode = f2 ? NoEdc ? "mode 2 no edc" : "mode 2 form 2" : "mode 2 form 1";
                text.Append($"LBA[{n:D6}, 0x{n:x5}], MSF[{baseline[at + 12]:X2}:{baseline[at + 13]:X2}:{baseline[at + 14]:X2}], {mode}, SubHeader[1](FileNum[00]), [2](ChannelNum[00]), [3](Submode[{baseline[at + 18]:X2}])[NoEOF, Form {(f2 ? 2 : 1)}], [4](CodingInfo[00])[]\n");
            } File.WriteAllText(Ecc, text.ToString());
            var h = await new HashCalculationService().CalculateAsync(Target, new());
            Inspection = new(Image, Log, SkeletonImageKind.Raw2352, 2352, 0, Count, [Entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator, h.Hashes["CRC32"], h.Hashes["MD5"], h.Hashes["SHA-1"], CompanionPaths: [Main],
                NoEdcLbas: NoEdc ? Enumerable.Range(11, 3).Select(n => Volume + n).ToHashSet() : null) { DicNativePostVolumeXaHeaders = ReadWitness() };
            Assert.Equal(Count - Volume, Inspection.DicNativePostVolumeXaHeaders.Count);
        }
        public IReadOnlyDictionary<long, byte[]> ReadWitness()
        { var type = typeof(DicLogImportService); var flags = BindingFlags.Static | BindingFlags.NonPublic; var parsed = type.GetMethod("ParseEccEdc", flags)!.Invoke(null, [Ecc, CancellationToken.None]); return (IReadOnlyDictionary<long, byte[]>)type.GetMethod("BuildNativePostVolumeXaHeaders", flags)!.Invoke(null, [parsed, Volume, Count])!; }
        private static void Build(long lba, byte[] payload, Span<byte> frame, byte submode) => SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, submode, 0, frame);
        public byte[] Frame(long lba) => File.ReadAllBytes(Image).AsSpan((int)lba * 2352, 2352).ToArray();
        public void ChangeFrame(long lba, Action<byte[]> action) { var bytes = File.ReadAllBytes(Image); var frame = Frame(lba); action(frame); frame.CopyTo(bytes, lba * 2352); File.WriteAllBytes(Image, bytes); }
        private byte[] SupplementaryRoot(byte number)
        {
            var b = new byte[2048]; int at = 0;
            void Add(uint extent, uint bytes, bool dir, byte[] name)
            {
                int n = DicJolietPrimaryExtentTests.Record(b.AsSpan(at), extent, bytes, dir, name); b[at] = (byte)(n + 14);
                b[at + n + 4] = dir ? (byte)0x8d : (byte)9; b[at + n + 5] = dir ? (byte)0x55 : (byte)0x11;
                b[at + n + 6] = (byte)'X'; b[at + n + 7] = (byte)'A'; b[at + n + 8] = number; at += n + 14;
            }
            Add(27, 2048, true, [0]); Add(27, 2048, true, [1]); Add(Entry.ExtentLba, (uint)Entry.DataLength, false, Encoding.BigEndianUnicode.GetBytes("Data.bin;1")); return b;
        }
        private void WritePvdLogs() { var text = new StringBuilder("========== Check Volume Descriptor ==========\n"); DicJolietPrimaryExtentTests.Dump(text, 16, pvd); if (svd is not null) DicJolietPrimaryExtentTests.Dump(text, 17, svd); File.WriteAllText(Main, text.ToString()); File.WriteAllText(Log, $"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nSystem Identifier: CD-RTOS CD-BRIDGE\nVolume Space Size: {Volume}\n"); }
        public void ChangePvd() { pvd[8] = (byte)'X'; ChangeFrame(16, b => Build(16, pvd, b, 8)); WritePvdLogs(); }
        public void CapturePartial(long? lba = null) { long selected = lba ?? Destination; var frame = Frame(selected); CdPregapScrambleService.ScrambleSectorInPlace(frame); const int n = 24 + 2044; var shifted = new byte[2352]; frame.AsSpan(0, n).CopyTo(shifted.AsSpan(2352 - n)); var text = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"); DicJolietPrimaryExtentTests.Dump(text, (int)selected, shifted); File.AppendAllText(Main, text.ToString()); }
        public async Task<SkeletonInspectionResult> RefreshExpected(SkeletonInspectionResult i) { var h = await new HashCalculationService().CalculateAsync(Target, new()); return i with { ExpectedImageCrc32 = h.Hashes["CRC32"], ExpectedImageMd5 = h.Hashes["MD5"], ExpectedImageSha1 = h.Hashes["SHA-1"] }; }
        public void ChangePrimaryRoot() { Both(pvd.AsSpan(158), 27); foreach (string file in new[] { Image, Target }) { var b = File.ReadAllBytes(file); Build(16, pvd, b.AsSpan(16 * 2352, 2352), 8); File.WriteAllBytes(file, b); } WritePvdLogs(); }
        public void ChangeSupplementarySize() { var descriptor = svd ?? throw new InvalidOperationException(); Both(descriptor.AsSpan(166), 16 * 1024 * 1024); foreach (string file in new[] { Image, Target }) { var b = File.ReadAllBytes(file); Build(17, descriptor, b.AsSpan(17 * 2352, 2352), 8); File.WriteAllBytes(file, b); } WritePvdLogs(); }
        public void ChangeBothForm2Payload() { foreach (string file in new[] { Image, Target }) { var b = File.ReadAllBytes(file); var payload = new byte[2324]; payload[2300 - 24] = 1; SkeletonResurrectionService.BuildMode2Form2Sector(Count - 1, payload, 0, 0, 32, 0, b.AsSpan((int)(Count - 1) * 2352, 2352)); File.WriteAllBytes(file, b); } }
        private static void Both(Span<byte> bytes, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, n); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], n); }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
    private sealed class Inline(Action<string> action) : IProgress<string> { public void Report(string value) => action(value); }
}
