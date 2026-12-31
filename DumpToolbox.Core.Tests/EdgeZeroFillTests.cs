using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class EdgeZeroFillTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DumpToolboxZeroEdge_" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Anchor = Enumerable.Range(1, 23).Select(i => (byte)i).ToArray();

    public EdgeZeroFillTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(32)]
    [InlineData(63)]
    public async Task FinalAudio_ZeroesSuffixAtByteBoundary_WithoutChangingLength(int boundary)
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(boundary).Clear();
        var (outcome, source, target) = await LastAsync(original, expected);
        SearchResult result = outcome.Results[1];
        Assert.True(result.Found, string.Join(Environment.NewLine, outcome.Messages));
        Assert.Equal(expected, await File.ReadAllBytesAsync(result.OutputPath!));
        Assert.Equal(target.Size, new FileInfo(result.OutputPath!).Length);
        Assert.Equal(Anchor.Concat(original), await File.ReadAllBytesAsync(source));
        Assert.Contains(outcome.Messages, m => m.Contains("zero-filled suffix", StringComparison.Ordinal) && m.Contains("every supplied hash verified", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(_root, ".dumptoolbox_edge_*"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(32)]
    [InlineData(64)]
    public async Task FirstAudio_ZeroesPrefixAtByteBoundary(int boundary)
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(0, boundary).Clear();
        string source = Write(original.Concat(Anchor).ToArray());
        HashTarget first = Target(expected, "first.bin"), next = Target(Anchor, "next.bin");
        var outcome = await new EdgeRecoveryService().RepairAudioEdgesAsync(source,
            [first, next], [Missing(first), Found(next, original.Length)], [0, 1], _root);
        Assert.True(outcome.Results[0].Found, string.Join(Environment.NewLine, outcome.Messages));
        Assert.Equal(expected, await File.ReadAllBytesAsync(outcome.Results[0].OutputPath!));
        Assert.Equal(original.Concat(Anchor), await File.ReadAllBytesAsync(source));
    }

    [Fact]
    public async Task FinalAudio_ScansBeyondSixteenMiB_AtReportedExampleOffset()
    {
        const int boundary = 0x1901770;
        byte[] original = new byte[boundary + 53];
        new Random(864).NextBytes(original);
        original[boundary] = 0x91;
        byte[] expected = original.ToArray();
        expected.AsSpan(boundary).Clear();
        var (outcome, _, _) = await LastAsync(original, expected);
        Assert.True(outcome.Results[1].Found);
        Assert.Equal(expected, await File.ReadAllBytesAsync(outcome.Results[1].OutputPath!));
        Assert.Contains(outcome.Messages, m => m.Contains("0x1901770 to end", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FinalAudio_CollapsesEquivalentBoundariesAcrossExistingZeros()
    {
        byte[] original = Payload(64);
        original[7] = original[8] = 0;
        byte[] expected = original.ToArray();
        expected.AsSpan(7).Clear();
        var (outcome, _, _) = await LastAsync(original, expected);
        Assert.True(outcome.Results[1].Found);
        Assert.Equal(1, outcome.Results[1].CrcCandidates);
        Assert.Contains(outcome.Messages, m => m.Contains("0x9 to end", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FirstAudio_PrefixSearchCrossesStreamingBufferBoundary()
    {
        const int boundary = 4 * 1024 * 1024 + 7;
        byte[] original = new byte[boundary + 61];
        new Random(92).NextBytes(original);
        original[boundary - 1] = 0x9B;
        byte[] expected = original.ToArray();
        expected.AsSpan(0, boundary).Clear();
        string source = Write(original.Concat(Anchor).ToArray());
        HashTarget first = Target(expected, "first.bin"), next = Target(Anchor, "next.bin");
        var outcome = await new EdgeRecoveryService().RepairAudioEdgesAsync(source,
            [first, next], [Missing(first), Found(next, original.Length)], [0, 1], _root);
        Assert.True(outcome.Results[0].Found);
        Assert.Equal(expected, await File.ReadAllBytesAsync(outcome.Results[0].OutputPath!));
    }

    [Fact]
    public async Task CrcOnlyTarget_DoesNotAuthorizeNonzeroEdgeReplacement()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(17).Clear();
        var (outcome, _, _) = await LastAsync(original, expected,
            Target(expected, "last.bin") with { Md5 = null, Sha1 = null });
        Assert.False(outcome.Results[1].Found);
        Assert.False(File.Exists(Path.Combine(_root, "last.bin")));
        Assert.Contains(outcome.Messages, m => m.Contains("requires a target MD5 or SHA-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SourceFilenameAsTarget_CreatesSeparateRecoveredOutput()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(17).Clear();
        var (outcome, source, _) = await LastAsync(original, expected, Target(expected, "source.bin"));
        Assert.True(outcome.Results[1].Found);
        Assert.NotEqual(source, outcome.Results[1].OutputPath);
        Assert.Equal(Anchor.Concat(original), await File.ReadAllBytesAsync(source));
        Assert.Equal(expected, await File.ReadAllBytesAsync(outcome.Results[1].OutputPath!));
    }

    [Fact]
    public async Task FirstAudioAfterData_UsesBothVerifiedBoundaries()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(0, 7).Clear();
        byte[] sourceBytes = Anchor.Concat(original).Concat(Anchor).ToArray();
        string source = Write(sourceBytes);
        HashTarget data = Target(Anchor, "data.bin"), first = Target(expected, "audio-first.bin"), next = Target(Anchor, "audio-next.bin");
        var outcome = await new EdgeRecoveryService().RepairAudioEdgesAsync(source,
            [data, first, next], [Found(data, 0), Missing(first), Found(next, Anchor.Length + original.Length)], [1, 2], _root);
        Assert.True(outcome.Results[1].Found);
        Assert.Equal(expected, await File.ReadAllBytesAsync(outcome.Results[1].OutputPath!));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrcHit_RejectsEitherIncorrectStrongHash_AndPreservesExistingOutput(bool wrongSha1)
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(17).Clear();
        HashTarget target = Target(expected, "last.bin");
        target = wrongSha1 ? target with { Sha1 = new string('0', 40) } : target with { Md5 = new string('0', 32) };
        string output = Path.Combine(_root, "last.bin");
        byte[] previous = [91, 92, 93];
        await File.WriteAllBytesAsync(output, previous);
        var (outcome, source, _) = await LastAsync(original, expected, target);
        Assert.False(outcome.Results[1].Found);
        Assert.Equal(previous, await File.ReadAllBytesAsync(output));
        Assert.Equal(Anchor.Concat(original), await File.ReadAllBytesAsync(source));
        Assert.Empty(Directory.GetFiles(_root, ".dumptoolbox_edge_*"));
    }

    [Fact]
    public async Task Sha1OnlyTarget_IsVerified()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(19).Clear();
        var (outcome, _, _) = await LastAsync(original, expected, Target(expected, "last.bin") with { Md5 = null });
        Assert.True(outcome.Results[1].Found);
        Assert.Equal(expected, await File.ReadAllBytesAsync(outcome.Results[1].OutputPath!));
    }

    [Fact]
    public async Task FullSizedWindow_CanBeRecoveredBeforeExtraSourceBytes()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(27).Clear();
        var (outcome, _, _) = await LastAsync(original, expected, extra: [71, 72, 73]);
        Assert.True(outcome.Results[1].Found);
        Assert.Equal(expected, await File.ReadAllBytesAsync(outcome.Results[1].OutputPath!));
    }

    [Fact]
    public async Task DisabledRepair_StillSavesUnmodifiedInspectionPartial()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(31).Clear();
        var (outcome, _, _) = await LastAsync(original, expected, enabled: false, partial: true);
        Assert.False(outcome.Results[1].Found);
        Assert.False(File.Exists(Path.Combine(_root, "last.bin")));
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(_root, "last.partial")));
        Assert.DoesNotContain(outcome.Messages, m => m.Contains("searching every byte boundary", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnverifiedNeighbour_DoesNotEstablishFinalAudioWindow()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(17).Clear();
        string source = Write(Anchor.Concat(original).ToArray());
        HashTarget previous = Target(Anchor, "anchor.bin"), last = Target(expected, "last.bin");
        var result = await new EdgeRecoveryService().RepairAudioEdgesAsync(source,
            [previous, last], [Missing(previous), Missing(last)], [0, 1], _root);
        Assert.False(result.Results[1].Found);
        Assert.False(File.Exists(Path.Combine(_root, "last.bin")));
        Assert.DoesNotContain(result.Messages, m => m.Contains("searching every byte boundary", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InternalAudio_IsNotIncludedInOuterEdgeZeroReplacement()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(17).Clear();
        string source = Write(Anchor.Concat(original).Concat(Anchor).ToArray());
        HashTarget first = Target(Anchor, "first.bin"), middle = Target(expected, "middle.bin"), last = Target(Anchor, "last.bin");
        var result = await new EdgeRecoveryService().RepairAudioEdgesAsync(source,
            [first, middle, last], [Found(first, 0), Missing(middle), Found(last, Anchor.Length + original.Length)], [0, 1, 2], _root);
        Assert.False(result.Results[1].Found);
        Assert.DoesNotContain(result.Messages, m => m.Contains("searching every byte boundary", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingletonAudio_UsesVerifiedDataBoundary(bool prefix)
    {
        byte[] original = Payload(64), expected = original.ToArray();
        if (prefix) expected.AsSpan(0, 17).Clear(); else expected.AsSpan(17).Clear();
        string source = Write(Anchor.Concat(original).ToArray());
        HashTarget data = Target(Anchor, "data.bin"), audio = Target(expected, "only-audio.bin");
        var result = await new EdgeRecoveryService().RepairAudioEdgesAsync(source,
            [data, audio], [Found(data, 0), Missing(audio)], [1], _root);
        Assert.True(result.Results[1].Found);
        Assert.Equal(expected, await File.ReadAllBytesAsync(result.Results[1].OutputPath!));
    }

    [Fact]
    public async Task CancelledSearch_WritesNoOutputOrScratch()
    {
        byte[] original = Payload(64), expected = original.ToArray();
        expected.AsSpan(17).Clear();
        string source = Write(Anchor.Concat(original).ToArray());
        HashTarget previous = Target(Anchor, "anchor.bin"), last = Target(expected, "last.bin");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new EdgeRecoveryService().RepairAudioEdgesAsync(source,
            [previous, last], [Found(previous, 0), Missing(last)], [0, 1], _root, cancellationToken: new(true)));
        Assert.False(File.Exists(Path.Combine(_root, "last.bin")));
        Assert.Empty(Directory.GetFiles(_root, ".dumptoolbox_edge_*"));
    }

    private async Task<(EdgeRecoveryOutcome Outcome, string Source, HashTarget Target)> LastAsync(
        byte[] original, byte[] expected, HashTarget? supplied = null, bool enabled = true, bool partial = false, byte[]? extra = null)
    {
        string source = Write(Anchor.Concat(original).Concat(extra ?? []).ToArray());
        HashTarget previous = Target(Anchor, "anchor.bin"), last = supplied ?? Target(expected, "last.bin");
        var result = await new EdgeRecoveryService().RepairAudioEdgesAsync(source,
            [previous, last], [Found(previous, 0), Missing(last)], [0, 1], _root,
            attemptRepair: enabled, savePartialForInspection: partial);
        return (result, source, last);
    }

    private string Write(byte[] bytes)
    {
        string source = Path.Combine(_root, "source.bin");
        File.WriteAllBytes(source, bytes);
        return source;
    }

    private static byte[] Payload(int length) => Enumerable.Range(0, length).Select(i => (byte)(i % 255 + 1)).ToArray();
    private static HashTarget Target(byte[] bytes, string name) => new(bytes.Length, Crc32.Compute(bytes),
        Convert.ToHexString(MD5.HashData(bytes)), OutputFileName: name, Sha1: Convert.ToHexString(SHA1.HashData(bytes)));
    private static SearchResult Missing(HashTarget target) => new(target, null, false, "Not found");
    private static SearchResult Found(HashTarget target, long offset) => new(target, offset, true, "Matched");

    public void Dispose() => Directory.Delete(_root, true);
}
