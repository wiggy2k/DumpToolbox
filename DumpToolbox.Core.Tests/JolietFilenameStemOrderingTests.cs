using DumpToolbox.Core.Mastering;
using Xunit;

namespace DumpToolbox.Core.Tests;

public sealed class JolietFilenameStemOrderingTests
{
    [Fact]
    public void StemOrderDiffersFromWholeIdentifierOrder()
    {
        var comparer = JolietOrderingCandidates.GetIdentifierComparer(JolietRecordOrdering.CaseSensitiveFilenameStemIdentifier)!;
        Assert.True(StringComparer.Ordinal.Compare("A.Z", "A-.A") > 0);
        Assert.True(comparer.Compare("A.Z", "A-.A") < 0);
        Assert.True(comparer.Compare("B.ext", "a.ext") < 0);
    }

    [Theory]
    [InlineData("A.ext;1", "A.other;27")]
    [InlineData("A.", "A")]
    public void EqualStemsDoNotInventAnExtensionTiePolicy(string a, string b)
    {
        var comparer = JolietNameComparers.CaseSensitiveFilenameStemIdentifier;
        Assert.Equal(0, comparer.Compare(a, b));
        var records = new[] { (Name: a, Primary: 8), (Name: b, Primary: 3) };
        Assert.Equal(new[] { b, a }, JolietOrderingCandidates.OrderRecords(records, comparer,
            _ => false, x => x.Name, x => x.Primary).Select(x => x.Name));
    }

    [Fact]
    public void LeadingDotsAndNonnumericSemicolonsRemainPartOfTheStem()
    {
        var comparer = JolietNameComparers.CaseSensitiveFilenameStemIdentifier;
        Assert.NotEqual(0, comparer.Compare(".hidden", ".other"));
        Assert.NotEqual(0, comparer.Compare("A;backup", "A"));
    }
}
