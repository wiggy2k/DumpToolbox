using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinSparseMode2BoundaryTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "mode1-mode2-marker-" + Guid.NewGuid().ToString("N"));
    public Iso2BinSparseMode2BoundaryTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, true);

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(8)]
    public async Task PublicConversionMaterializesOneCanonicalMode2MarkerAndPreservesCookedData(int submode)
    {
        byte[] cooked = Cooked(), expected = Baseline(cooked);
        SkeletonResurrectionService.BuildMode2Form1Sector(36, new byte[2048], 0, 0, (byte)submode, 0, expected.AsSpan(36 * 2352, 2352));
        string iso = Path.Combine(directory, "disc.iso"), output = Path.Combine(directory, "disc.bin");
        await File.WriteAllBytesAsync(iso, cooked);
        await new Iso2BinService().ConvertAsync(iso, output, Iso2BinModeSelection.Mode1, target: Target(expected));
        Assert.Equal(expected, await File.ReadAllBytesAsync(output));
        Assert.Equal(cooked, await File.ReadAllBytesAsync(iso));
        Assert.Equal(2, Directory.GetFiles(directory).Length);
    }

    [Fact]
    public async Task ExplicitMetadataKeepsCapturedMode1FrameInsteadOfTryingSparseMarker()
    {
        byte[] cooked = Cooked(), baseline = Baseline(cooked), expected = (byte[])baseline.Clone();
        SkeletonResurrectionService.BuildMode2Form1Sector(36, new byte[2048], 0, 0, 0, 0, expected.AsSpan(36 * 2352, 2352));
        string iso = Path.Combine(directory, "disc.iso"), output = Path.Combine(directory, "disc.bin"), metadata = Path.Combine(directory, "disc_EccEdc.txt");
        await File.WriteAllBytesAsync(iso, cooked);
        await File.WriteAllTextAsync(metadata, "LBA[000036, 0x00024], mode 1");
        await new Iso2BinService().ConvertAsync(iso, output, Iso2BinModeSelection.Mode1, metadata, target: Target(expected));
        Assert.Equal(baseline, await File.ReadAllBytesAsync(output));
    }

    [Theory]
    [InlineData("bad-md5")]
    [InlineData("bad-sha1")]
    [InlineData("no-strong")]
    [InlineData("bad-size")]
    [InlineData("bad-crc")]
    [InlineData("nonzero-marker")]
    [InlineData("inside-volume")]
    [InlineData("noncanonical-baseline")]
    [InlineData("other-mode2")]
    [InlineData("wrong-boundary")]
    [InlineData("invalid-pvd")]
    [InlineData("endian-disagreement")]
    [InlineData("actual-length-mismatch")]
    [InlineData("bcd-address-limit")]
    public async Task UnsafeOrWrongHashCandidatePreservesBaselineAndDeletesTemporaryFiles(string scenario)
    {
        byte[] cooked = Cooked();
        if (scenario == "nonzero-marker") cooked[36 * 2048] = 1;
        if (scenario == "inside-volume") Both(cooked.AsSpan(16 * 2048 + 80), 37);
        if (scenario == "invalid-pvd") cooked[16 * 2048] = 0;
        if (scenario == "endian-disagreement") BinaryPrimitives.WriteUInt32BigEndian(cooked.AsSpan(16 * 2048 + 84), 21);
        byte[] baseline = Baseline(cooked);
        if (scenario == "noncanonical-baseline") baseline[5 * 2352 + 2300] ^= 1;
        if (scenario == "other-mode2") SkeletonResurrectionService.BuildMode2Form1Sector(4, new byte[2048], 0, 0, 0, 0, baseline.AsSpan(4 * 2352, 2352));
        byte[] expected = (byte[])baseline.Clone();
        int marker = scenario == "wrong-boundary" ? 37 : 36;
        SkeletonResurrectionService.BuildMode2Form1Sector(marker, new byte[2048], 0, 0, 0, 0, expected.AsSpan(marker * 2352, 2352));
        HashTarget target = Target(expected);
        target = scenario switch
        {
            "bad-md5" => target with { Md5 = new string('0', 32) },
            "bad-sha1" => target with { Sha1 = new string('0', 40) },
            "no-strong" => target with { Md5 = null, Sha1 = null },
            "bad-size" => target with { Size = target.Size + 2352 },
            "bad-crc" => target with { Crc32 = target.Crc32 ^ 1 },
            "bcd-address-limit" => target with { Size = 449851L * 2352 },
            _ => target
        };
        if (scenario == "actual-length-mismatch") baseline = baseline[..^1];
        string path = Path.Combine(directory, "baseline.bin");
        await File.WriteAllBytesAsync(path, baseline);
        var progress = new Messages();
        Assert.False(await Iso2BinService.TryMatchMode1SparseMode2BoundaryAsync(path,
            scenario == "bcd-address-limit" ? 449851 : 40, target, new(target.Size, Crc32.Compute(baseline)), progress, default));
        Assert.Equal(baseline, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(directory));
        if (scenario is "bad-md5" or "bad-sha1") Assert.Contains(progress.Values, text => text.StartsWith("Mode 1 CRC candidate:"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforeOrDuringCandidateCreationPreservesBaseline(bool duringCandidate)
    {
        byte[] baseline = Baseline(Cooked()), expected = (byte[])baseline.Clone();
        SkeletonResurrectionService.BuildMode2Form1Sector(36, new byte[2048], 0, 0, 9, 0, expected.AsSpan(36 * 2352, 2352));
        string path = Path.Combine(directory, "baseline.bin"); await File.WriteAllBytesAsync(path, baseline);
        using var stop = new CancellationTokenSource();
        if (!duringCandidate) stop.Cancel();
        var progress = new Messages(text => { if (text.StartsWith("Mode 1 CRC candidate:")) stop.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Iso2BinService.TryMatchMode1SparseMode2BoundaryAsync(path, 40, Target(expected), new(baseline.Length, Crc32.Compute(baseline)), progress, stop.Token));
        Assert.Equal(baseline, await File.ReadAllBytesAsync(path)); Assert.Single(Directory.GetFiles(directory));
    }

    private static byte[] Cooked()
    {
        byte[] cooked = new byte[40 * 2048];
        for (int i = 5 * 2048; i < 6 * 2048; i++) cooked[i] = (byte)(i * 19 + 7);
        int p = 16 * 2048; cooked[p] = 1; "CD001"u8.CopyTo(cooked.AsSpan(p + 1)); cooked[p + 6] = 1; Both(cooked.AsSpan(p + 80), 20);
        return cooked;
    }
    private static byte[] Baseline(byte[] cooked)
    {
        byte[] raw = new byte[40 * 2352];
        for (int lba = 0; lba < 40; lba++) SkeletonResurrectionService.BuildMode1Sector(lba, cooked.AsSpan(lba * 2048, 2048), raw.AsSpan(lba * 2352, 2352));
        return raw;
    }
    private static void Both(Span<byte> bytes, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    private static HashTarget Target(byte[] raw) => new(raw.Length, Crc32.Compute(raw), Convert.ToHexString(MD5.HashData(raw)), Sha1: Convert.ToHexString(SHA1.HashData(raw)));
    private sealed class Messages(Action<string>? action = null) : IProgress<string>
    { internal List<string> Values { get; } = []; public void Report(string value) { Values.Add(value); action?.Invoke(value); } }
}
