using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietCaseFoldRecoveryTests
{
    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "md5")][InlineData(2, "capture")]
    [InlineData(1, "missing")][InlineData(2, "source")]
    public async Task LoggedParentCandidateCanRestoreCaseSensitiveNamespace(int mode, string fault)
    {
        using var f = await DicJolietRecordOnlyRecoveryTests.Fixture.Create(mode, folded: true);
        (f.Before, f.Target) = (f.Target, f.Before);
        File.WriteAllBytes(f.Image, f.Target);
        var expected = await new HashCalculationService().CalculateAsync(f.Image, new());
        File.WriteAllBytes(f.Image, f.Before);
        f.Baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var i = f.Inspection with { ExpectedImageCrc32 = expected.Hashes["CRC32"],
            ExpectedImageMd5 = expected.Hashes["MD5"], ExpectedImageSha1 = expected.Hashes["SHA-1"] };
        var current = f.Current with { RecordOrdering = JolietRecordOrdering.CaseInsensitiveUcs2Identifier,
            PathTableOrdering = JolietPathTableOrdering.CaseInsensitiveUcs2Identifier };
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
        if (fault == "missing") f.Matches.Remove(f.Matches.Keys.First());
        if (fault == "source") File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]);
        var messages = new List<string>();
        bool accepted = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 2, 0, f.Before.Length), f.Matches,
                f.Sources, current, false, f.Baseline, new Sink(messages)) == true
            : await new DicJolietLoggedParentOrderingRecoveryService().TryRecoverAsync(i, f.Image, f.Matches,
                f.Sources, current, f.Baseline, new Sink(messages)) is not null;
        Assert.True(accepted == (fault is "direct" or "shared"), string.Join(" | ", messages));
        Assert.Equal(accepted ? f.Target : f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.case-fold-candidate"));
    }

    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "capture")][InlineData(2, "missing")]
    [InlineData(1, "source")][InlineData(2, "framing")]
    [InlineData(1, "no-strong")][InlineData(2, "redumper")]
    [InlineData(1, "record-policy")]
    public async Task ClosedSourceNamespaceSupportsOneJointFoldedCandidate(int mode, string fault)
    {
        using var f = await DicJolietRecordOnlyRecoveryTests.Fixture.Create(mode, folded: true);
        var i = f.Inspection; var current = f.Current;
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
        if (fault == "missing") f.Matches.Remove(f.Matches.Keys.First());
        if (fault == "source") { File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]); File.SetLastWriteTimeUtc(f.Matches.Values.First().SourcePath, new DateTime(1998, 1, 1, 0, 0, 0, DateTimeKind.Utc)); }
        if (fault == "framing") i = i with { NoEdcLbas = new HashSet<long> { 29 } };
        if (fault == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "redumper") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        if (fault == "record-policy") current = current with { RecordOrdering = JolietRecordOrdering.PreservePrimaryRecordOrder };
        var messages = new List<string>();
        bool accepted = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 2, 0, f.Before.Length), f.Matches, f.Sources, current, false, f.Baseline, new Sink(messages)) == true
            : await new DicJolietCaseFoldRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, current, f.Baseline, new Sink(messages)) is not null;
        Assert.True(accepted == (fault is "shared" or "direct"), string.Join(" | ", messages));
        Assert.Equal(accepted ? f.Target : f.Before, File.ReadAllBytes(f.Image));
        if (accepted) Assert.Contains(messages, s => s.StartsWith("JOLIET CASE FOLD MATCHED:"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.case-fold-candidate"));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task SourceMutationOrCancellationCannotPromote(bool cancel)
    {
        using var f = await DicJolietRecordOnlyRecoveryTests.Fixture.Create(1, folded: true);
        using var stop = new CancellationTokenSource(); bool reached = false;
        var progress = new Callback(s => { if (!s.StartsWith("JOLIET CASE FOLD:")) return; reached = true;
            if (cancel) stop.Cancel(); else { File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]); File.SetLastWriteTimeUtc(f.Matches.Values.First().SourcePath, new DateTime(1998, 1, 1, 0, 0, 0, DateTimeKind.Utc)); } });
        var task = new DicJolietCaseFoldRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); else Assert.Null(await task);
        Assert.True(reached); Assert.Equal(f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.case-fold-candidate"));
    }
    private sealed class Sink(List<string> lines) : IProgress<string> { public void Report(string value) => lines.Add(value); }
    private sealed class Callback(Action<string> action) : IProgress<string> { public void Report(string value) => action(value); }
}
