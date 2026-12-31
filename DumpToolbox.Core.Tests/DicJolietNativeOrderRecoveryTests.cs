namespace DumpToolbox.Core.Tests;

public sealed class DicJolietNativeOrderRecoveryTests
{
    [Theory] [InlineData(1, "shared")] [InlineData(2, "shared")]
    [InlineData(1, "md5")] [InlineData(2, "sha1")]
    [InlineData(1, "capture")] [InlineData(2, "partial-table")]
    [InlineData(1, "source")] [InlineData(2, "fault")]
    [InlineData(1, "no-table-inversion")] [InlineData(2, "no-record-inversion")]
    [InlineData(1, "pair-geometry")] [InlineData(2, "unknown-native")]
    public async Task CompletePairedTreesSupportOneJointNativeRecordAndTableCandidate(int mode, string fault)
    {
        string fixture = fault is "no-table-inversion" or "no-record-inversion" ? "native-order-" + fault : "native-order";
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(mode, fixture, nativeVersioned: true, repeatedPrimary: true);
        var i = f.Inspection;
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 34 } };
        if (fault == "partial-table") f.PartialAt(34);
        if (fault == "source") f.Matches.Remove(f.Matches.Keys.First());
        if (fault == "fault") i = i with { NoEdcLbas = new HashSet<long> { 30 } };
        if (fault == "pair-geometry") f.Mutate(34, p => p[12] ^= 1);
        if (fault == "unknown-native") f.RemoveNativeEvidence(20);
        byte[] before = File.ReadAllBytes(f.Image); var hashes = await new HashCalculationService().CalculateAsync(f.Image, new()); var messages = new List<string>();
        bool accepted = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, f.Built, f.Matches, f.Sources, f.Current, false, hashes, new Immediate(messages)) == true
            : await new DicJolietNativeOrderRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, f.Current, hashes, new Immediate(messages)) is not null;
        Assert.True(fault == "shared" ? accepted : !accepted, string.Join(" | ", messages));
        Assert.Equal(accepted ? File.ReadAllBytes(f.Target) : before, File.ReadAllBytes(f.Image));
        if (accepted) Assert.Contains(messages, s => s.Contains("JOLIET NATIVE ORDER: Every actual target"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.native-order-candidate"));
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task FinalSourceMutationAndCancellationCannotPromote(bool cancel)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(1, "native-order", nativeVersioned: true);
        using var stop = new CancellationTokenSource(); bool reached = false; byte[] before = File.ReadAllBytes(f.Image);
        var callback = new Callback(s => { if (!s.StartsWith("JOLIET NATIVE ORDER: One", StringComparison.Ordinal)) return; reached = true;
            if (cancel) stop.Cancel(); else { var m = f.Matches.Values.First(); File.WriteAllBytes(m.SourcePath, new byte[12]); File.SetLastWriteTimeUtc(m.SourcePath, f.Time.UtcDateTime); } });
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicJolietNativeOrderRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, callback, stop.Token));
        else Assert.Null(await new DicJolietNativeOrderRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, callback));
        Assert.True(reached); Assert.Equal(before, File.ReadAllBytes(f.Image));
    }
    private sealed class Immediate(List<string> lines) : IProgress<string> { public void Report(string s) => lines.Add(s); }
    private sealed class Callback(Action<string> action) : IProgress<string> { public void Report(string s) => action(s); }
}
