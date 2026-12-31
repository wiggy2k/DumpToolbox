namespace DumpToolbox.Core.Tests;

public sealed class DicJolietTypeMRootPaddingRecoveryTests
{
    [Theory] [InlineData(1)] [InlineData(2)]
    public async Task ClaimedPrimaryControlMustActuallyEqualCompleteLoggedPrimaryOrder(int mode)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(mode, "type-m", nativeVersioned: true);
        var importer = new DicLogImportService();
        var sorted = await importer.PreviewMatchedJolietVariationAsync(f.Inspection, f.Matches, f.Sources, false,
            new(DumpToolbox.Core.Mastering.JolietRecordOrdering.CaseSensitiveUcs2Identifier, f.Current.PathTableOrdering!.Value, true,
                DumpToolbox.Core.Mastering.JolietNameShortening.Preserve, false));
        string changed = Path.Combine(f.Root, "different-control.bin");
        await importer.MaterializeJolietPreviewAsync(f.Image, changed, sorted); File.Copy(changed, f.Image, true);
        byte[] before = File.ReadAllBytes(f.Image); var hashes = await new HashCalculationService().CalculateAsync(f.Image, new());
        // The declared control still says PRIMARY. Even a target-compatible
        // padding change cannot override the contradictory serialized control.
        Assert.Null(await new DicJolietTypeMRootPaddingRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, hashes));
        Assert.Equal(before, File.ReadAllBytes(f.Image));
    }
    [Theory] [InlineData(1, "shared")] [InlineData(2, "shared")]
    [InlineData(1, "shared-casefold")] [InlineData(2, "shared-casefold")]
    [InlineData(1, "md5")] [InlineData(2, "sha1")]
    [InlineData(1, "captured-record")] [InlineData(2, "partial-padding")]
    [InlineData(1, "source")] [InlineData(2, "raw-recipe")]
    [InlineData(1, "existing-nonzero-pad")] [InlineData(2, "unknown-native")]
    [InlineData(1, "unknown-native-padding")] [InlineData(2, "native-pad-disagrees")]
    public async Task OneNativePaddingPlusWholeIdentifierCandidatePreservesEveryOtherPolicy(int mode, string fault)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(mode, fault == "shared-casefold" ? "type-m-casefold" : "type-m", nativeVersioned: true, repeatedPrimary: true);
        if (fault == "shared") Assert.Equal(DumpToolbox.Core.Mastering.JolietRecordOrdering.PreservePrimaryRecordOrder, f.Current.RecordOrdering);
        var i = f.Inspection;
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "captured-record") i = i with { DicExactMainInfoLbas = new HashSet<long> { 30 } };
        if (fault == "partial-padding") f.PartialAt(35);
        if (fault == "source") f.Matches.Remove(f.Matches.Keys.First());
        if (fault == "raw-recipe") i = i with { NoEdcLbas = new HashSet<long> { 35 } };
        if (fault == "existing-nonzero-pad") f.Mutate(35, p => p[9] = 77);
        if (fault == "unknown-native") i = i with { CompanionPaths = [] };
        if (fault == "unknown-native-padding") f.RemoveNativeEvidence(25);
        if (fault == "native-pad-disagrees") f.Mutate(25, p => p[9] ^= 1);
        byte[] before = File.ReadAllBytes(f.Image); var hashes = await new HashCalculationService().CalculateAsync(f.Image, new());
        var messages = new List<string>();
        bool accepted = fault.StartsWith("shared", StringComparison.Ordinal)
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, f.Built, f.Matches, f.Sources, f.Current, false, hashes, new Immediate(messages)) == true
            : await new DicJolietTypeMRootPaddingRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, f.Current, hashes, new Immediate(messages)) is not null;
        Assert.True(fault.StartsWith("shared", StringComparison.Ordinal) ? accepted : !accepted, string.Join(" | ", messages));
        Assert.Equal(accepted ? File.ReadAllBytes(f.Target) : before, File.ReadAllBytes(f.Image));
        if (accepted) Assert.Contains(messages, s => s.Contains("JOLIET TYPE-M: Every actual target"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.type-m-padding-candidate"));
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task FinalSourceMutationAndCancellationCannotPromote(bool cancel)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(2, "type-m", nativeVersioned: true, repeatedPrimary: true);
        using var stop = new CancellationTokenSource(); bool reached = false; byte[] before = File.ReadAllBytes(f.Image);
        var callback = new Callback(s => { if (!s.StartsWith("JOLIET TYPE-M: One", StringComparison.Ordinal)) return; reached = true;
            if (cancel) stop.Cancel(); else { var m = f.Matches.Values.First(); File.WriteAllBytes(m.SourcePath, new byte[12]); File.SetLastWriteTimeUtc(m.SourcePath, f.Time.UtcDateTime); } });
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicJolietTypeMRootPaddingRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, callback, stop.Token));
        else Assert.Null(await new DicJolietTypeMRootPaddingRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, callback));
        Assert.True(reached); Assert.Equal(before, File.ReadAllBytes(f.Image));
    }
    private sealed class Immediate(List<string> lines) : IProgress<string> { public void Report(string s) => lines.Add(s); }
    private sealed class Callback(Action<string> action) : IProgress<string> { public void Report(string s) => action(s); }
}
