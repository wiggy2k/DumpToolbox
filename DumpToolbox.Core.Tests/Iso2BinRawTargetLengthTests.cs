using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinRawTargetLengthTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "raw-target-length-" + Guid.NewGuid().ToString("N"));
    public Iso2BinRawTargetLengthTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);
    private string P(string name) => Path.Combine(root, name);
    private static HashTarget Target(byte[] data) => new(data.Length, Crc32.Compute(data),
        Convert.ToHexString(MD5.HashData(data)), Sha1: Convert.ToHexString(SHA1.HashData(data)));

    private static byte[] Data(int meaningful, int total, int mode = 1, int first = 0)
    {
        var bytes = new byte[total * 2352];
        for (int lba = 0; lba < total; lba++)
        {
            var payload = new byte[2048];
            if (lba < meaningful) new Random(lba + 532).NextBytes(payload);
            if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba + first, payload, bytes.AsSpan(lba * 2352, 2352));
            else SkeletonResurrectionService.BuildMode2Form1Sector(lba + first, payload, 0, 0, 8, 0, bytes.AsSpan(lba * 2352, 2352));
        }
        return bytes;
    }

    [Theory]
    [InlineData(1, 75)]
    [InlineData(1, 150)]
    [InlineData(2, 2)]
    public async Task RawSourceGetsCanonicalBlankTailOnlyAfterEveryHashMatches(int mode, int tail)
    {
        byte[] source = Data(8, 8, mode), expected = Data(8, 8 + tail, mode);
        File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("output.bin"), Iso2BinModeSelection.Auto, target: Target(expected));
        Assert.True(result.TargetVerification!.Matched);
        Assert.Equal(expected, File.ReadAllBytes(result.OutputPath));
        Assert.Equal(source, File.ReadAllBytes(P("source.bin")));
        Assert.Equal(8 + tail, result.SectorCount);
        Assert.Equal(expected.Length, result.OutputBytes);
        Assert.Equal(source.Length, result.InputBytes);
        Assert.Empty(Directory.GetFiles(root, "*.target-length-*"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    public async Task ExactPrefixPreservesItsBytesAndOriginalSectorAddresses(int origin)
    {
        byte[] source = Data(10, 10, first: origin), expected = source[..(8 * 2352)];
        File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("output.bin"), Iso2BinModeSelection.Auto, target: Target(expected));
        Assert.True(result.TargetVerification!.Matched);
        Assert.Equal(expected, File.ReadAllBytes(result.OutputPath));
        Assert.Equal(source, File.ReadAllBytes(P("source.bin")));
        Assert.Equal(8, result.SectorCount);
    }

    [Theory]
    [InlineData("md5")]
    [InlineData("sha1")]
    [InlineData("crc-only")]
    public async Task MissingOrIncorrectStrongHashKeepsOriginalRawLength(string fault)
    {
        byte[] source = Data(10, 10), expected = source[..(8 * 2352)];
        var target = Target(expected);
        target = fault switch { "md5" => target with { Md5 = new string('0', 32) }, "sha1" => target with { Sha1 = new string('0', 40) }, _ => target with { Md5 = null, Sha1 = null } };
        File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("output.bin"), Iso2BinModeSelection.Auto, target: target);
        Assert.False(result.TargetVerification!.Matched);
        Assert.Equal(source, File.ReadAllBytes(result.OutputPath));
        Assert.Equal(source, File.ReadAllBytes(P("source.bin")));
        Assert.Equal(10, result.SectorCount);
        Assert.Empty(Directory.GetFiles(root, "*.target-length-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CueResizingRequiresTheDataTrackToBeTheEntireSelectedOutput(bool ignoreAudio)
    {
        byte[] data = Data(10, 10), audio = Enumerable.Repeat((byte)0x5a, 2 * 2352).ToArray(), original = data.Concat(audio).ToArray();
        byte[] expected = data[..(8 * 2352)];
        File.WriteAllBytes(P("disc.bin"), original);
        File.WriteAllText(P("disc.cue"), "FILE \"disc.bin\" BINARY\n TRACK 01 MODE1/2352\n INDEX 01 00:00:00\n TRACK 02 AUDIO\n INDEX 00 00:00:10\n INDEX 01 00:00:11\n");
        var result = await new Iso2BinService().ConvertCueAsync(P("disc.cue"), P("output.bin"), target: Target(expected), ignoreAudio: ignoreAudio);
        Assert.Equal(ignoreAudio, result.TargetVerification!.Matched);
        Assert.Equal(ignoreAudio ? expected : original, File.ReadAllBytes(result.OutputPath));
        Assert.Equal(original, File.ReadAllBytes(P("disc.bin")));
        Assert.Equal(ignoreAudio ? 8 : 12, result.SectorCount);
        Assert.Equal(ignoreAudio ? expected.Length : original.Length, result.OutputBytes);
        var cue = await new Iso2BinService().InspectCueAsync(result.OutputCuePath!);
        Assert.Equal(ignoreAudio ? 8 : 12, cue.TotalSectors);
        Assert.Equal(ignoreAudio ? 1 : 2, cue.Tracks.Count);
    }

    [Fact]
    public async Task MoreThan155MissingSectorsDoesNotEnterLengthRecovery()
    {
        byte[] source = Data(4, 4);
        File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("output.bin"), Iso2BinModeSelection.Auto, target: Target(Data(4, 160)));
        Assert.False(result.TargetVerification!.Matched);
        Assert.Equal(source, File.ReadAllBytes(result.OutputPath));
    }
}
