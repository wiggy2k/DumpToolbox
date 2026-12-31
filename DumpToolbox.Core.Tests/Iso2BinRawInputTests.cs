using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinRawInputTests : IDisposable
{
    readonly string root=Path.Combine(Path.GetTempPath(),"iso2bin-raw-"+Guid.NewGuid().ToString("N"));
    public Iso2BinRawInputTests()=>Directory.CreateDirectory(root);
    public void Dispose()=>Directory.Delete(root,true);
    string PathFor(string name)=>Path.Combine(root,name);
    static HashTarget Target(byte[] b)=>new(b.Length,Crc32.Compute(b),Convert.ToHexString(MD5.HashData(b)),Sha1:Convert.ToHexString(SHA1.HashData(b)));
    static byte[] Data(int count,int mode=1,int submode=8,int first=0,bool edc=true)
    {
        var data=new byte[count*2352];
        for(int l=0;l<count;l++){
            var payload=new byte[mode==3?2324:2048];new Random(l+21).NextBytes(payload);
            if(mode==1)SkeletonResurrectionService.BuildMode1Sector(l+first,payload,data.AsSpan(l*2352,2352));
            else if(mode==2)SkeletonResurrectionService.BuildMode2Form1Sector(l+first,payload,0,0,(byte)submode,0,data.AsSpan(l*2352,2352));
            else SkeletonResurrectionService.BuildMode2Form2Sector(l+first,payload,0,0,0x20,0,data.AsSpan(l*2352,2352),generateEdc:edc);
        }
        return data;
    }
    async Task<Iso2BinResult> Run(byte[] source,HashTarget? target=null)
    {
        File.WriteAllBytes(PathFor("input.bin"),source);
        var result=await new Iso2BinService().ConvertAsync(PathFor("input.bin"),PathFor("output.bin"),Iso2BinModeSelection.Auto,target:target);
        Assert.Equal(source,File.ReadAllBytes(PathFor("input.bin")));return result;
    }
    [Fact] public async Task RawDetectionWinsWhenBothSizesDivideAndXaMarkerConflicts()
    {
        var b=Data(128);"CD001"u8.CopyTo(b.AsSpan(16*2352+17));"CD-XA001"u8.CopyTo(b.AsSpan(16*2352+16+1024));
        File.WriteAllBytes(PathFor("input.bin"),b);var i=await new Iso2BinService().InspectAsync(PathFor("input.bin"));
        Assert.True(i.IsRaw2352);Assert.Equal(128,i.SectorCount);Assert.True(i.XaMarkerFound);Assert.Equal(CdSectorMode.Mode1,i.SuggestedMode);
    }
    [Fact] public async Task VerifiedRawProtectionAnomalyIsCopiedUnchanged()
    {
        var b=Data(4);b[2064]^=1;var r=await Run(b,Target(b));Assert.True(r.TargetVerification!.Matched);Assert.Equal(b,File.ReadAllBytes(r.OutputPath));
    }
    [Fact] public async Task MissingTargetNeverNormalizesRawBytes()
    {
        var b=Data(4);b[16]^=27;var r=await Run(b);Assert.Equal(b,File.ReadAllBytes(r.OutputPath));
    }
    [Fact] public async Task CanonicalRepairsRecoverSyncAddressEdcAndEcc()
    {
        var expected=Data(5);var b=(byte[])expected.Clone();b[1]=0;b[2352+14]=0x29;b[2*2352+2064]^=3;b[3*2352+2248]^=8;
        var r=await Run(b,Target(expected));Assert.True(r.TargetVerification!.Matched);Assert.Equal(expected,File.ReadAllBytes(r.OutputPath));
    }
    [Fact] public async Task RawMode2UsesExistingXaProfilesWithoutChangingPayloads()
    {
        var source=Data(5,2,8);var expected=Data(5,2,0);var r=await Run(source,Target(expected));Assert.True(r.TargetVerification!.Matched);Assert.Equal(expected,File.ReadAllBytes(r.OutputPath));
    }
    [Theory][InlineData(true)][InlineData(false)]
    public async Task NonblankForm2KeepsAll2324BytesWithBothEdcLayouts(bool wantedEdc)
    {
        var expected=Data(4,3,edc:wantedEdc);var b=Data(4,3,edc:!wantedEdc);
        var r=await Run(b,Target(expected));Assert.True(r.TargetVerification!.Matched);Assert.Equal(expected,File.ReadAllBytes(r.OutputPath));
    }
    [Fact] public async Task WrongStrongHashRejectsCrcCandidateAndKeepsSource()
    {
        var original=Data(4,3);var expected=(byte[])original.Clone();original[2348]^=4;
        var r=await Run(original,Target(expected) with{Md5=new string('0',32)});Assert.False(r.TargetVerification!.Matched);Assert.Equal(original,File.ReadAllBytes(r.OutputPath));
    }
    [Fact] public async Task RawLengthMismatchDoesNotTruncateOrPad()
    {
        var b=Data(4);var r=await Run(b,Target(Data(5)));Assert.False(r.TargetVerification!.Matched);Assert.Equal(b,File.ReadAllBytes(r.OutputPath));
    }
    [Fact] public async Task PartialRawSectorIsRejectedBeforeReplacingOutput()
    {
        File.WriteAllBytes(PathFor("input.bin"),Data(4).Concat(new byte[7]).ToArray());File.WriteAllBytes(PathFor("output.bin"),[42]);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>new Iso2BinService().ConvertAsync(PathFor("input.bin"),PathFor("output.bin"),Iso2BinModeSelection.Auto));Assert.Equal(new byte[]{42},File.ReadAllBytes(PathFor("output.bin")));
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task CueTargetRepairsOnlyDataAndOptionallyOmitsAudio(bool ignoreAudio)
    {
        var data=Data(4,2,8);var expected=Data(4,2,0);var audio=Enumerable.Repeat((byte)0x5a,3*2352).ToArray();var original=data.Concat(audio).ToArray();
        File.WriteAllBytes(PathFor("disc.bin"),original);File.WriteAllText(PathFor("disc.cue"),"FILE \"disc.bin\" BINARY\n TRACK 01 MODE2/2352\n INDEX 01 00:00:00\n TRACK 02 AUDIO\n INDEX 00 00:00:04\n INDEX 01 00:00:05\n");
        var r=await new Iso2BinService().ConvertCueAsync(PathFor("disc.cue"),PathFor("out.bin"),target:Target(expected),ignoreAudio:ignoreAudio);
        Assert.True(r.TargetVerification!.Matched);Assert.Equal(ignoreAudio?expected:expected.Concat(audio).ToArray(),File.ReadAllBytes(r.OutputPath));Assert.Equal(original,File.ReadAllBytes(PathFor("disc.bin")));
        var cue=File.ReadAllText(r.OutputCuePath!);Assert.Equal(!ignoreAudio,cue.Contains("AUDIO"));Assert.Equal(ignoreAudio?1:2,r.TrackCount);
        var inspected=await new Iso2BinService().InspectCueAsync(r.OutputCuePath!);Assert.Equal(ignoreAudio?4:7,inspected.TotalSectors);
    }
    [Fact] public async Task IgnoredMissingAudioFileDoesNotBlockRawDataAndRenumbersCue()
    {
        var data=Data(4,first:300);File.WriteAllBytes(PathFor("data.bin"),data);
        File.WriteAllText(PathFor("disc.cue"),"FILE \"missing.wav\" WAVE\n TRACK 01 AUDIO\n INDEX 01 00:00:00\nFILE \"data.bin\" BINARY\n TRACK 02 MODE1/2352\n INDEX 01 00:00:00\n");
        var r=await new Iso2BinService().ConvertCueAsync(PathFor("disc.cue"),PathFor("out.bin"),target:Target(data),ignoreAudio:true);
        Assert.True(r.TargetVerification!.Matched);Assert.Equal(data,File.ReadAllBytes(r.OutputPath));Assert.Contains("TRACK 01 MODE1/2352",File.ReadAllText(r.OutputCuePath!));Assert.False(File.Exists(PathFor("missing.wav")));
    }
    [Fact] public async Task InvalidCueIndexIsRejectedBeforeReplacingOutput()
    {
        File.WriteAllBytes(PathFor("data.bin"),Data(4));File.WriteAllBytes(PathFor("out.bin"),[42]);
        foreach(string tracks in new[]{"TRACK 01 MODE1/2352\n INDEX 01 00:00:04", "TRACK 01 MODE1/2352\n INDEX 01 00:00:00\n INDEX 01 00:00:01", "TRACK 01 MODE1/2352\n INDEX 01 00:60:00", "TRACK 01 MODE1/2352\n INDEX 01 00:00:00\n TRACK 01 AUDIO\n INDEX 01 00:00:02"}){
            File.WriteAllText(PathFor("bad.cue"),"FILE \"data.bin\" BINARY\n "+tracks+"\n");await Assert.ThrowsAnyAsync<Exception>(()=>new Iso2BinService().ConvertCueAsync(PathFor("bad.cue"),PathFor("out.bin")));Assert.Equal(new byte[]{42},File.ReadAllBytes(PathFor("out.bin")));}
    }
    [Fact] public async Task CancellationKeepsExistingOutputAndRemovesTrials()
    {
        var b=Data(4,3);b[2348]^=1;File.WriteAllBytes(PathFor("input.bin"),b);File.WriteAllBytes(PathFor("out.bin"),[42]);using var cancel=new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>new Iso2BinService().ConvertAsync(PathFor("input.bin"),PathFor("out.bin"),Iso2BinModeSelection.Auto,target:Target(Data(4,3)),activity:new Callback(s=>{if(s.StartsWith("Raw framing trial"))cancel.Cancel();}),cancellationToken:cancel.Token));
        Assert.Equal(new byte[]{42},File.ReadAllBytes(PathFor("out.bin")));Assert.Empty(Directory.GetFiles(root,"*.partial*"));
    }
    sealed class Callback(Action<string> callback):IProgress<string>{public void Report(string s)=>callback(s);}

    [Theory][InlineData(false)][InlineData(true)] public async Task UniformXaTrialKeepsOtherXaFieldsAndNonblankForm2(bool wrongStrongHash)
    {
        byte[] Make(byte sub){var b=new byte[5*2352];for(int l=0;l<4;l++){var p=Enumerable.Repeat((byte)(l+1),2048).ToArray();SkeletonResurrectionService.BuildMode2Form1Sector(l,p,7,2,sub,3,b.AsSpan(l*2352,2352));}var f=Enumerable.Repeat((byte)0x61,2324).ToArray();SkeletonResurrectionService.BuildMode2Form2Sector(4,f,11,4,0x28,6,b.AsSpan(4*2352,2352));return b;}
        var expected=Make(0);var source=Make(8);var target=Target(expected);if(wrongStrongHash)target=target with{Md5=new string('0',32)};
        var r=await Run(source,target);Assert.Equal(!wrongStrongHash,r.TargetVerification!.Matched);Assert.Equal(wrongStrongHash?source:expected,File.ReadAllBytes(r.OutputPath));
    }
    [Fact] public async Task CrcOnlyTargetDoesNotAuthorizeRawRepair()
    {
        var expected=Data(4);var source=(byte[])expected.Clone();source[2064]^=1;
        var r=await Run(source,new HashTarget(expected.Length,Crc32.Compute(expected)));Assert.False(r.TargetVerification!.Matched);Assert.Equal(source,File.ReadAllBytes(r.OutputPath));
    }
    [Fact] public async Task AudioFirstTargetHashesOnlyDataAndPreservesItsAddress()
    {
        var audio=Enumerable.Repeat((byte)0x7c,3*2352).ToArray();var data=Data(4,first:3);File.WriteAllBytes(PathFor("disc.bin"),audio.Concat(data).ToArray());
        File.WriteAllText(PathFor("disc.cue"),"FILE \"disc.bin\" BINARY\n TRACK 01 AUDIO\n INDEX 01 00:00:00\n TRACK 02 MODE1/2352\n INDEX 01 00:00:03\n");
        var result=await new Iso2BinService().ConvertCueAsync(PathFor("disc.cue"),PathFor("out.bin"),target:Target(data));
        Assert.True(result.TargetVerification!.Matched);Assert.Equal(3*2352,result.TargetVerification.OutputOffset);Assert.Equal(audio.Concat(data).ToArray(),File.ReadAllBytes(result.OutputPath));
    }
    [Fact] public async Task MultipleDataTracksCannotSilentlyChooseOneTarget()
    {
        File.WriteAllBytes(PathFor("disc.bin"),Data(4));File.WriteAllText(PathFor("disc.cue"),"FILE \"disc.bin\" BINARY\n TRACK 01 MODE1/2352\n INDEX 01 00:00:00\n TRACK 02 MODE1/2352\n INDEX 01 00:00:02\n");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>new Iso2BinService().ConvertCueAsync(PathFor("disc.cue"),PathFor("out.bin"),target:Target(Data(2))));Assert.False(File.Exists(PathFor("out.bin")));
    }
    [Fact] public async Task AmbiguousUnframedBinRequiresCue()
    {
        File.WriteAllBytes(PathFor("audio.bin"),new byte[128*2352]);var result=await new Iso2BinService().InspectAsync(PathFor("audio.bin"));Assert.True(result.RequiresCue);Assert.False(result.IsSupported);
    }
    [Fact] public async Task CueCannotMislabelRawFramesAsCooked()
    {
        File.WriteAllBytes(PathFor("disc.bin"),Data(128));File.WriteAllText(PathFor("disc.cue"),"FILE \"disc.bin\" BINARY\n TRACK 01 MODE1/2048\n INDEX 01 00:00:00\n");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>new Iso2BinService().ConvertCueAsync(PathFor("disc.cue"),PathFor("out.bin")));Assert.False(File.Exists(PathFor("out.bin")));
    }
    [Fact] public async Task StoredFirstPregapAndVirtualLaterGapProduceCorrectCookedAddresses()
    {
        File.WriteAllBytes(PathFor("one.iso"),new byte[4*2048]);File.WriteAllBytes(PathFor("two.iso"),new byte[2*2048]);
        File.WriteAllText(PathFor("disc.cue"),"FILE \"one.iso\" BINARY\n TRACK 01 MODE1/2048\n INDEX 00 00:00:00\n INDEX 01 00:00:02\n POSTGAP 00:00:03\nFILE \"two.iso\" BINARY\n TRACK 02 MODE1/2048\n PREGAP 00:00:04\n INDEX 01 00:00:00\n");
        var r=await new Iso2BinService().ConvertCueAsync(PathFor("disc.cue"),PathFor("out.bin"));var bytes=File.ReadAllBytes(r.OutputPath);
        Assert.Equal(new byte[]{0,1,0x73},bytes.AsSpan(12,3).ToArray()); // LBA -2, before track 1 INDEX 01.
        Assert.Equal(new byte[]{0,2,9},bytes.AsSpan(4*2352+12,3).ToArray()); // 4 physical - 2 prefix + 3 postgap + 4 pregap.
    }
}
