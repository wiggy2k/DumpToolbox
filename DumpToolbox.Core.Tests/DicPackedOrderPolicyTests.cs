using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicPackedOrderPolicyTests
{
    [Fact]
    public void KnownFormatterKeepsItsExplicitPolicies()
    {
        var record = JolietRecordOrdering.CaseSensitiveUcs2Identifier;
        var table = JolietPathTableOrdering.CaseInsensitiveUcs2Identifier;
        Assert.Equal(new[] { (record, table) }, DicJolietPackedOrderRecoveryService.CandidatePolicies(record, table, false));
        Assert.Equal(new[] { (record, table) }, DicJolietPackedOrderRecoveryService.CandidatePolicies(record, table, false, true));
    }

    [Fact]
    public void EncodedPackedCombinationRequiresNativeAliasesAndReversibleSourceNames()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var sjis = System.Text.Encoding.GetEncoding(932);
        var matches = new Dictionary<string, SkeletonSourceMatch>();
        foreach (string name in new[] { "珠樹", "川瀬" })
        {
            string primary = "/" + System.Text.Encoding.Latin1.GetString(sjis.GetBytes(name)) + "/A.BIN";
            var e = new SkeletonContentEntry(primary, 40, 3, null, null);
            matches[primary] = new(e, "unused", "", false, SourceRelativePath: name + "/a.bin");
        }
        Assert.True(DicJolietPackedOrderRecoveryService.HasFoldedShiftJisEvidence(matches));
        var policies = DicJolietPackedOrderRecoveryService.CandidatePolicies(JolietRecordOrdering.CaseInsensitiveUcs2Identifier,
            JolietPathTableOrdering.CaseInsensitiveUcs2Identifier, true, true);
        Assert.Contains((JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder, JolietPathTableOrdering.PreservePrimaryRecordDirectoryOrder), policies);
        var first = matches.Keys.First(); matches[first] = matches[first] with { SourceRelativePath = "😀/a.bin" };
        Assert.False(DicJolietPackedOrderRecoveryService.HasFoldedShiftJisEvidence(matches));
        Assert.False(DicJolietPackedOrderRecoveryService.HasFoldedShiftJisEvidence(new Dictionary<string, SkeletonSourceMatch>()));
    }

    [Fact]
    public void AnonymousPackedWindowDoesNotExpandIntoFormattingPermutations()
    {
        foreach (var record in Enum.GetValues<JolietRecordOrdering>())
        foreach (var table in Enum.GetValues<JolietPathTableOrdering>())
        {
            var policies = DicJolietPackedOrderRecoveryService.CandidatePolicies(record, table, true);
            Assert.InRange(policies.Count, 1, 5);
            Assert.Equal((record, table), policies[0]);
            Assert.Equal(policies.Count, policies.Distinct().Count());
            if (record is JolietRecordOrdering.PreservePrimaryRecordOrder or JolietRecordOrdering.CaseSensitiveUcs2Identifier or JolietRecordOrdering.CaseInsensitiveUcs2Identifier)
                Assert.Contains((JolietRecordOrdering.PreservePrimaryRecordOrder, JolietPathTableOrdering.PreservePrimaryDirectoryOrder), policies);
        }
    }
}
