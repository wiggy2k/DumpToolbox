using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class VobCdWizardNamingTests
{
    [Theory]
    [InlineData("CD Wizard (c) VOB 1997, 98", true)]
    [InlineData("CD WIZARD (C) VOB 1998", true)]
    [InlineData("Publisher CD Wizard (c) VOB 1997, 98", false)]
    [InlineData("CD Wizard", false)]
    public void CompleteVendorStampSupportsUnversionedNativeRecordOrder(string stamp, bool expected)
    {
        var rules = new JolietNamingRuleSet("older-rules.ini", true, [], []);
        var profile = JolietNamingRuleService.FindMatch(rules, new("", "", stamp));
        Assert.Equal(expected, profile is not null);
        if (profile is null) return;
        Assert.Equal(JolietFileVersioning.None, profile.FileVersioning);
        Assert.Equal(JolietRecordOrdering.PreservePrimaryRecordOrder, profile.RecordOrdering);
        Assert.Equal(JolietPathTableOrdering.CaseSensitiveUcs2Identifier, profile.PathTableOrdering);
    }

    [Fact]
    public void ExplicitProfileAndDisabledRulesTakePrecedence()
    {
        var identity = new IsoMasteringIdentity("", "", "CD Wizard (c) VOB 1997, 98");
        var custom = new JolietNamingProfile("custom", "custom", "", "VOB", "*", new HashSet<string> { "Level1" },
            JolietFileVersioning.Version1, JolietRecordOrdering.CaseSensitiveUcs2Identifier, JolietPathTableOrdering.PreservePrimaryDirectoryOrder);
        Assert.Same(custom, JolietNamingRuleService.FindMatch(new("custom.ini", true, [custom], []), identity));
        Assert.Null(JolietNamingRuleService.FindMatch(new("disabled.ini", false, [], []), identity));
    }
}
