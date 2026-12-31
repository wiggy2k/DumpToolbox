namespace DumpToolbox.Core.Tests;

public sealed class DicLoggedAliasOrderTests
{
    [Fact]
    public void NumericAliasMustExplainAnOrderingInversionWithinOneDirectory()
    {
        Assert.True(DicLoggedAliasOrderRecoveryService.HasAliasInversion([
            ("DOCS/RELEASE.TXT", "docs/release.txt"), ("DOCS/RELEAS~1.DOC", "docs/Release Notes.doc")]));
        Assert.False(DicLoggedAliasOrderRecoveryService.HasAliasInversion([
            ("DOCS/ALPHA.TXT", "docs/alpha.txt"), ("DOCS/RELEAS~1.DOC", "docs/Release Notes.doc")]));
        Assert.False(DicLoggedAliasOrderRecoveryService.HasAliasInversion([
            ("ONE/RELEASE.TXT", "one/release.txt"), ("TWO/RELEAS~1.DOC", "two/Release Notes.doc")]));
        Assert.False(DicLoggedAliasOrderRecoveryService.HasAliasInversion([
            ("DOCS/RELEASE.TXT", "docs/release.txt"), ("DOCS/RELEASE.DOC", "docs/Release Notes.doc")]));
    }
}
