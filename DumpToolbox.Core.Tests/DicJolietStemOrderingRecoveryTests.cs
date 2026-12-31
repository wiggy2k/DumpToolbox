namespace DumpToolbox.Core.Tests;
public sealed class DicJolietStemOrderingRecoveryTests
{
    [Theory] [InlineData(1, false)] [InlineData(2, false)] [InlineData(1, true)] [InlineData(2, true)]
    public async Task StableComparatorTiesAreOneBoundedAlternativeWithoutChangingPrimaryRecords(int mode, bool wrongSha)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(mode, "stem-stable", nativeVersioned: true, repeatedPrimary: true);
        var before = File.ReadAllBytes(f.Image); var messages = new List<string>();
        var i = wrongSha ? f.Inspection with { ExpectedImageSha1 = new string('0', 40) } : f.Inspection;
        var result = await new DicJolietStemOrderingRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, new Immediate(messages));
        Assert.Equal(!wrongSha, result is not null);
        Assert.Equal(wrongSha ? before : File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
        Assert.Contains(messages, s => s.Contains("stable-current"));
        Assert.Equal(2, messages.Count(s => s.StartsWith("JOLIET STEM: Complete", StringComparison.Ordinal)));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task LateSourceMutationAndCancellationCannotPromoteStemCandidate(bool cancel)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(2, "stem");
        f.Inspection = f.Inspection with { Entries = f.Inspection.Entries.Select(e => e with { Sha1 = null }).ToArray() };
        var before = File.ReadAllBytes(f.Image); using var stop = new CancellationTokenSource(); bool reached = false;
        var callback = new Callback(s => { if (!s.StartsWith("JOLIET STEM: Complete", StringComparison.Ordinal)) return; reached = true;
            if (cancel) stop.Cancel(); else { var m = f.Matches.Values.First(); File.WriteAllBytes(m.SourcePath, Enumerable.Repeat((byte)111, 12).ToArray()); File.SetLastWriteTimeUtc(m.SourcePath, f.Time.UtcDateTime); } });
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicJolietStemOrderingRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, callback, stop.Token));
        else Assert.Null(await new DicJolietStemOrderingRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, callback));
        Assert.True(reached); Assert.Equal(before, File.ReadAllBytes(f.Image)); Assert.Empty(Directory.GetFiles(f.Root, "*.stem-record-candidate"));
    }
    [Theory]
    [InlineData(1, "shared")] [InlineData(2, "shared")]
    [InlineData(1, "unversioned")] [InlineData(2, "unversioned")]
    [InlineData(1, "md5")] [InlineData(2, "sha1")]
    [InlineData(1, "capture")] [InlineData(2, "known")]
    [InlineData(1, "source")] [InlineData(2, "zero")]
    [InlineData(1, "header")] [InlineData(2, "native-missing")]
    [InlineData(1, "missing-physical-witness")]
    [InlineData(1, "reversed-physical")] [InlineData(2, "reversed-physical")]
    [InlineData(1, "primary-tie")] [InlineData(2, "primary-tie")]
    [InlineData(1, "version-only-profile")] [InlineData(2, "version-only-profile")]
    [InlineData(1, "explicit-record-profile")] [InlineData(2, "explicit-record-profile")]
    public async Task OneSourceLogWitnessedRecordPermutationRetainsCurrentPolicies(int mode, string fault)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(mode, fault switch { "unversioned" => "stem-unversioned", "reversed-physical" => "stem-reversed", "primary-tie" => "stem-tie", "version-only-profile" => "stem-toast", "explicit-record-profile" => "stem-locked", _ => "stem" });
        var i = f.Inspection;
        if (fault is "version-only-profile" or "explicit-record-profile")
        {
            var profile = JolietNamingRuleService.ResolveForInspection(f.Inspection, out _, out _); Assert.NotNull(profile);
            if (fault == "version-only-profile") { Assert.Null(profile!.RecordOrdering); Assert.Equal(JolietFileVersioning.None, profile.FileVersioning); }
            else Assert.Equal(DumpToolbox.Core.Mastering.JolietRecordOrdering.CaseSensitiveUcs2Identifier, profile!.RecordOrdering);
        }
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 30 } };
        if (fault == "known") f.PartialCapture();
        if (fault == "source") f.Matches.Remove(f.Matches.Keys.First());
        if (fault == "zero") i = i with { DicExactZeroSectorLbas = new HashSet<long> { 30 } };
        if (fault == "header") f.MutateRaw(30, b => b[14] ^= 1);
        if (fault == "native-missing") i = i with { CompanionPaths = [] };
        if (fault == "missing-physical-witness")
            foreach (string key in f.Matches.Keys.ToArray()) f.Matches[key] = f.Matches[key] with { SourceRelativePath = null };
        var before = File.ReadAllBytes(f.Image); var messages = new List<string>();
        var hashes = await new HashCalculationService().CalculateAsync(f.Image, new());
        bool accepted;
        if (fault is "shared" or "unversioned" or "primary-tie" or "version-only-profile") accepted = await new DicRebuildRecoveryService().TryRecoverAsync(i, f.Built, f.Matches, f.Sources, f.Current, false, hashes, new Immediate(messages)) == true;
        else accepted = await new DicJolietStemOrderingRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, f.Current, hashes, new Immediate(messages)) is not null;
        Assert.True(fault is "shared" or "unversioned" or "primary-tie" or "version-only-profile" ? accepted : !accepted, string.Join(" | ", messages));
        Assert.Equal(accepted ? File.ReadAllBytes(f.Target) : before, File.ReadAllBytes(f.Image));
        if (accepted) Assert.Contains(messages, m => m.Contains("JOLIET STEM: Every actual target") ||
            fault == "primary-tie" && m.Contains("JOLIET RECORD ONLY: Complete captured primary order"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.stem-record-candidate"));
    }
    private sealed class Immediate(List<string> lines) : IProgress<string> { public void Report(string s) => lines.Add(s); }
    private sealed class Callback(Action<string> callback) : IProgress<string> { public void Report(string s) => callback(s); }
}



