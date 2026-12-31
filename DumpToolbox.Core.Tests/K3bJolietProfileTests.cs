using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class K3bJolietProfileTests
{
    private const string Application = "K3B THE CD KREATOR VERSION 0.9 (C) 2003 SEBASTIAN TRUEG AND THE K3B TEAM";
    private static JolietNamingRuleSet Rules(bool enabled = true, params JolietNamingProfile[] profiles)
        => new("legacy.ini", enabled, profiles, []);

    [Theory]
    [InlineData("LINUX", Application, "K3b - Version 0.9")]
    [InlineData("linux", "k3b the cd kreator version 0.9", "k3B - version 0.9")]
    [InlineData(" LINUX ", Application + " ", " K3b - Version 0.9 ")]
    public void ExactFormatterVersionOmitsSupplementaryVersions(string system, string application, string preparer)
    {
        var profile = JolietNamingRuleService.FindMatch(Rules(), new(system, application, preparer));
        Assert.NotNull(profile);
        Assert.Equal("BuiltInK3b09", profile.Section);
        Assert.Equal(JolietFileVersioning.None, profile.FileVersioning);
        Assert.Equal(JolietRecordOrdering.CaseSensitiveUcs2Identifier, profile.RecordOrdering);
        Assert.Equal(JolietPathTableOrdering.CaseSensitiveUcs2Identifier, profile.PathTableOrdering);
        Assert.True(JolietNamingRuleService.ProfileAllows(profile, "Level1"));
        Assert.False(JolietNamingRuleService.ProfileExplicitlyAllows(profile, "OpaqueTildeAlias"));
    }

    [Theory]
    [InlineData("", Application, "K3b - Version 0.9")]
    [InlineData("OTHER", Application, "K3b - Version 0.9")]
    [InlineData("LINUX", "", "K3b - Version 0.9")]
    [InlineData("LINUX", Application, "")]
    [InlineData("LINUX", Application, "K3b - Version 0.90")]
    [InlineData("LINUX", Application, "K3b - Version 0.9.1")]
    [InlineData("LINUX", "K3B THE CD KREATOR VERSION 0.90", "K3b - Version 0.9")]
    [InlineData("LINUX", "K3B THE CD KREATOR VERSION 0.9.1", "K3b - Version 0.9")]
    [InlineData("LINUX", "NOT K3B THE CD KREATOR VERSION 0.9", "K3b - Version 0.9")]
    [InlineData("LINUX", Application, "Publisher K3b - Version 0.9")]
    public void IncompleteConflictingOrOtherVersionsDoNotSelectTheRule(string system, string application, string preparer)
        => Assert.Null(JolietNamingRuleService.FindMatch(Rules(), new(system, application, preparer)));

    [Fact]
    public void GloballyDisabledRulesRemainDisabled()
        => Assert.Null(JolietNamingRuleService.FindMatch(Rules(false), new("LINUX", Application, "K3b - Version 0.9")));

    [Fact]
    public void ExistingMatchingProfileRetainsItsExplicitPolicy()
    {
        var custom = new JolietNamingProfile("User", "Custom K3b", "K3B", "", "*",
            new HashSet<string>(["Level1"]), JolietFileVersioning.Version1,
            JolietRecordOrdering.PreservePrimaryRecordOrder, JolietPathTableOrdering.PreservePrimaryDirectoryOrder);
        Assert.Same(custom, JolietNamingRuleService.FindMatch(Rules(true, custom), new("LINUX", Application, "K3b - Version 0.9")));
    }
}
