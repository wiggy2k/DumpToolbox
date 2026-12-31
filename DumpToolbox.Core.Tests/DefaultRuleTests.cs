using DumpToolbox.Core;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

[CollectionDefinition("Default rule files", DisableParallelization = true)]
public sealed class DefaultRuleFileCollection { }

// These tests temporarily replace shared default INI files. Other collections
// must finish reading the defaults before the files are removed or restored.
[Collection("Default rule files")]
public sealed class DefaultRuleTests
{
    [Fact]
    public void FoxBurnerResidueIsAHashTrialSelectedByPreparerAndBlankSystemId()
    {
        var rules = LoadFreshEofDefaults();
        var rule = Assert.Single(EofSlackRuleService.FindMatches(rules, "", "", "FOXBURNER"));
        Assert.Equal(31, rule.DeltaSectors);
        Assert.Equal(2048, rule.TailBlockSize);
        Assert.Equal(EofSlackApplyMode.HashTrial, rule.ApplyMode);
        Assert.False(rule.RequireSameFileSource);
        Assert.Empty(EofSlackRuleService.FindMatches(rules, "OTHER", "", "FOXBURNER"));
        Assert.Empty(EofSlackRuleService.FindMatches(rules, "", "FOXBURNER", ""));
    }

    [Theory]
    [InlineData(8, false, true, true)]
    [InlineData(8, true, true, false)]
    [InlineData(8, false, false, false)]
    [InlineData(9, false, true, false)]
    [InlineData(0, false, true, false)]
    public void LegacyEofCatalogGainsFoxBurnerWithoutRewritingOrOverridingUserChoices(
        int version, bool disabledOverride, bool globallyEnabled, bool expected)
    {
        string path = EofSlackRuleService.ExternalFilePath;
        byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        try
        {
            string text = "[EOF-SlackData-Fix]\nEnabled=" + globallyEnabled + "\nFormatVersion=" + version + "\n" +
                (disabledOverride ? "[RuleFoxBurner31]\nEnabled=false\n" : "");
            File.WriteAllText(path, text);
            var rules = EofSlackRuleService.Load();
            Assert.Equal(expected, EofSlackRuleService.FindMatches(rules, "", "", "FOXBURNER").Count == 1);
            Assert.Equal(text, File.ReadAllText(path));
        }
        finally { Restore(path, original); }
    }

    [Fact]
    public void CreativeDigitalResearchSelectsCaseFoldedRecordsAndPrimaryVersions()
    {
        var profile = JolietNamingRuleService.FindMatch(LoadFreshJolietDefaults(), new("", "", "Creative Digital Research"));
        Assert.NotNull(profile);
        Assert.Equal(JolietRecordOrdering.CaseInsensitiveUcs2Identifier, profile.RecordOrdering);
        Assert.Equal(JolietPathTableOrdering.CaseSensitiveUcs2Identifier, profile.PathTableOrdering);
        Assert.Equal(JolietFileVersioning.MatchPrimary, profile.FileVersioning);
    }
    [Fact]
    public void WinOnCdSpaceSpellingFollowsLoggedPrimaryVersionsWithoutChangingExistingUdfProfile()
    {
        var rules=LoadFreshJolietDefaults();
        var profile=JolietNamingRuleService.FindMatch(rules,new("","","WINONCD ISO 9660 FORMATTER VER. 1,3,0,39"));
        Assert.NotNull(profile);Assert.Equal(JolietFileVersioning.MatchPrimary,profile.FileVersioning);
        var existing=JolietNamingRuleService.FindMatch(rules,new("","","WINONCD ISO-9660/UDF FORMATTER"));
        Assert.NotNull(existing);Assert.Equal(JolietFileVersioning.Version1,existing.FileVersioning);
    }
    [Fact]
    public void StarBurnPreparerSelectsUnversionedSupplementaryIdentifiers()
    {
        var profile=JolietNamingRuleService.FindMatch(LoadFreshJolietDefaults(),new("SYSTEMID","","STARBURN SDK"));
        Assert.NotNull(profile);Assert.Equal(JolietFileVersioning.None,profile.FileVersioning);
        Assert.Equal(JolietRecordOrdering.DirectoriesFirstLowercaseFoldedUcs2Identifier,profile.RecordOrdering);
    }
    [Fact]
    public void EasyCdCreator010BridgeRetainsCrossFileRuleAndSameFileHashTrial()
    {
        var rules = LoadFreshEofDefaults();
        var candidates = EofSlackRuleService.FindMatches(rules, "CD-RTOS CD-BRIDGE",
            "EASY CD CREATOR 5.3 (010)", "").Where(r => r.DeltaSectors == 2592 && r.BufferSectorCount == 0).ToArray();
        Assert.Contains(candidates, r => r.RequireSameFileSource);
        Assert.Contains(candidates, r => !r.RequireSameFileSource);
        Assert.Equal(EofSlackApplyMode.Direct, Assert.Single(candidates, r => !r.RequireSameFileSource).ApplyMode);
        Assert.Equal(EofSlackApplyMode.HashTrial, Assert.Single(candidates, r => r.RequireSameFileSource).ApplyMode);
        Assert.DoesNotContain(EofSlackRuleService.FindMatches(rules, "",
            "EASY CD CREATOR 5.3 (010)", ""), r => r.DeltaSectors == 2592 && r.BufferSectorCount == 0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OlderCeQuadratProfilesGainOrderingDefaultsWithoutReplacingExplicitChoices(bool legacy, bool explicitChoice)
    {
        string ini = JolietNamingRuleService.ExternalFilePath, imagePath = Path.GetTempFileName();
        byte[]? original = File.Exists(ini) ? File.ReadAllBytes(ini) : null;
        try
        {
            string formatter = legacy ? "CEQUDRAT" : "CEQUADRAT";
            File.WriteAllText(ini, "[Joliet-Naming]\nEnabled=true\n[Profile001]\nName=CeQuadrat\nDataPreparerContains=" + formatter +
                "\nMethods=All\nFileVersioning=Version1\n" + (explicitChoice ? "RecordOrdering=PreservePrimaryRecordOrder\nPathTableOrdering=PreservePrimaryDirectoryOrder\n" : ""));
            var image = new byte[17 * 2048]; image[16 * 2048] = 1; "CD001"u8.CopyTo(image.AsSpan(16 * 2048 + 1));
            System.Text.Encoding.ASCII.GetBytes(formatter).CopyTo(image, 16 * 2048 + 446); File.WriteAllBytes(imagePath, image);
            var i = new SkeletonInspectionResult(imagePath, "", SkeletonImageKind.Cooked2048, 2048, 0, 17, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
            var profile = JolietNamingRuleService.ResolveForInspection(i, out _, out _);
            Assert.NotNull(profile);
            var synthesisProfile = JolietNamingRuleService.FindMatch(JolietNamingRuleService.Load(), new("", "", formatter));
            Assert.NotNull(synthesisProfile);
            Assert.Equal(profile.RecordOrdering, synthesisProfile.RecordOrdering);
            Assert.Equal(profile.PathTableOrdering, synthesisProfile.PathTableOrdering);
            Assert.Equal(profile.FileVersioning, synthesisProfile.FileVersioning);
            Assert.Equal(explicitChoice ? JolietRecordOrdering.PreservePrimaryRecordOrder : JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier, profile.RecordOrdering);
            Assert.Equal(explicitChoice ? JolietPathTableOrdering.PreservePrimaryDirectoryOrder : JolietPathTableOrdering.CaseSensitiveUcs2Identifier, profile.PathTableOrdering);
        }
        finally { Restore(ini, original); File.Delete(imagePath); }
    }

    [Fact]
    public void CdProducer17ResidueIsAnOptionalHashVerifiedCandidate()
    {
        var rules = LoadFreshEofDefaults();
        var rule = Assert.Single(EofSlackRuleService.FindMatches(rules, "", "", "CD-PRODUCER, VERSION 1.7"));
        Assert.Equal(31, rule.DeltaSectors);
        Assert.Equal(EofSlackApplyMode.HashTrial, rule.ApplyMode);
        Assert.True(rule.RequireSameFileSource);
    }

    [Fact]
    public void EofDefaultsIncludeBlankSystemIdEasyCdCreatorRule()
    {
        EofSlackRuleSet rules = LoadFreshEofDefaults();

        IReadOnlyList<EofSlackRule> matches = EofSlackRuleService.FindMatches(
            rules,
            systemId: string.Empty,
            applicationId: "EASY CD CREATOR 5.3 (031)",
            dataPreparerId: string.Empty);

        EofSlackRule rule = Assert.Single(matches);
        Assert.Equal(10, rule.DeltaSectors);
        Assert.Equal("MEDIUM", rule.Confidence);

        IReadOnlyList<EofSlackRule> cdRtosMatches = EofSlackRuleService.FindMatches(
            rules,
            systemId: "CD-RTOS CD-BRIDGE",
            applicationId: "EASY CD CREATOR 5.3 (031)",
            dataPreparerId: string.Empty);

        Assert.DoesNotContain(cdRtosMatches, candidate => candidate.DeltaSectors == 10 && candidate.ApplyMode == EofSlackApplyMode.Direct);
    }

    [Fact]
    public void EofDefaultsApplyOnlyFullyProvenResidueDirectly()
    {
        EofSlackRuleSet rules = LoadFreshEofDefaults();

        EofSlackRule finalBuilder = Assert.Single(EofSlackRuleService.FindMatches(
            rules, string.Empty, "FINALBUILDER 8", string.Empty));
        Assert.Equal(32, finalBuilder.DeltaSectors);
        Assert.Equal(EofSlackApplyMode.Direct, finalBuilder.ApplyMode);

        EofSlackRule[] easyCd158 = EofSlackRuleService.FindMatches(
            rules, string.Empty, "EASY CD CREATOR 5.3 (158)", string.Empty).ToArray();
        Assert.Equal(new long[] { 10, 3072 }, easyCd158.Select(rule => rule.DeltaSectors).Order().ToArray());
        Assert.All(easyCd158, rule => Assert.Equal(EofSlackApplyMode.HashTrial, rule.ApplyMode));

        EofSlackRule[] easyCd010 = EofSlackRuleService.FindMatches(
            rules, string.Empty, "EASY CD CREATOR 5.3 (010)", string.Empty).ToArray();
        Assert.Contains(easyCd010, rule => rule.DeltaSectors == 10 && rule.ApplyMode == EofSlackApplyMode.HashTrial);
        Assert.Contains(easyCd010, rule => rule.DeltaSectors == 3072 && rule.ApplyMode == EofSlackApplyMode.HashTrial);

        Assert.Empty(EofSlackRuleService.FindMatches(
            rules, string.Empty, string.Empty, "QUICKTOPIX 2.20"));
        Assert.Equal(
            EofSlackApplyMode.HashTrial,
            Assert.Single(EofSlackRuleService.FindMatches(
                rules, string.Empty, "ROXIO BURN ENGINE 2.1", string.Empty)).ApplyMode);

        EofSlackRule easyCd42 = Assert.Single(EofSlackRuleService.FindMatches(
            rules, "CD-RTOS CD-BRIDGE", "EASY CD CREATOR 4.2 (292)", string.Empty), rule => rule.DeltaSectors == 24);
        Assert.Equal(24, easyCd42.DeltaSectors);
        Assert.Equal(EofSlackApplyMode.HashTrial, easyCd42.ApplyMode);
        EofSlackRule buffered = Assert.Single(EofSlackRuleService.FindMatches(
            rules, "CD-RTOS CD-BRIDGE", "EASY CD CREATOR 5.1 (104)", string.Empty), rule => rule.BufferSectorCount > 0);
        Assert.Equal(EofSlackApplyMode.HashTrial, buffered.ApplyMode);
        Assert.Equal(2592, buffered.DeltaSectors);
        Assert.Equal(27, buffered.BufferSectorCount);
        Assert.Equal(-4, buffered.BufferSectorOffsetStep);

        var omi = Assert.Single(EofSlackRuleService.FindMatches(rules, "", "", "OMI_QUICKTOPIX 1.02"));
        Assert.Equal(EofSlackApplyMode.HashTrial, omi.ApplyMode);
        Assert.Equal(128, omi.DeltaSectors);
        Assert.Equal(512, omi.TailBlockSize);
        Assert.Equal(524288, omi.MinimumFileLengthBytes);
        Assert.True(omi.RequireSameFileSource);
        Assert.Empty(EofSlackRuleService.FindMatches(rules, "", "", "OMI_QUICKTOPIX 2.0.3"));
    }

    [Fact]
    public void JolietDefaultsSelectEvidenceBackedProfiles()
    {
        JolietNamingRuleSet rules = LoadFreshJolietDefaults();

        AssertProfile(
            rules,
            new IsoMasteringIdentity(
                "APPLE COMPUTER, INC., TYPE: 0002",
                "TOAST ISO 9660 BUILDER",
                string.Empty),
            "Apple/Roxio/Sonic Toast",
            "Level1", "PunctuationElision", "SeparatorInsensitive", "NumericAlias");

        Assert.Null(JolietNamingRuleService.FindMatch(
            rules,
            new IsoMasteringIdentity(
                "UNRELATED SYSTEM",
                "TOAST ISO 9660 BUILDER",
                string.Empty)));

        AssertProfile(
            rules,
            new IsoMasteringIdentity(string.Empty, string.Empty, "HOTBURN V2.0"),
            "Iomega HotBurn 2.0",
            "NumericAlias");

        AssertProfile(
            rules,
            new IsoMasteringIdentity(string.Empty, string.Empty, "CeQuadrat 32bit ISO-9660 Formatter"),
            "CeQuadrat ISO formatter",
            "SeparatorInsensitive", "NumericAlias", "OpaqueTildeAlias");

        AssertProfile(
            rules,
            new IsoMasteringIdentity(string.Empty, string.Empty, "CEQUDRAT 32BIT ISO-9660 FORMATTER"),
            "CeQuadrat ISO formatter (legacy spelling)",
            "SeparatorInsensitive", "NumericAlias", "OpaqueTildeAlias");

        AssertProfile(
            rules,
            new IsoMasteringIdentity(string.Empty, string.Empty, "ROXIO WINONCD ISO-9660/UDF FORMATTER"),
            "Roxio WinOnCD formatter",
            "SeparatorInsensitive", "NumericAlias", "OpaqueTildeAlias");

        JolietNamingProfile nero = AssertProfile(
            rules,
            new IsoMasteringIdentity(string.Empty, "NERO BURNING ROM", string.Empty),
            "Nero",
            "Level1", "Level2", "PunctuationElision", "SeparatorInsensitive", "NumericAlias", "OpaqueTildeAlias");
        Assert.Equal(JolietFileVersioning.MatchPrimary, nero.FileVersioning);
        Assert.Equal(JolietRecordOrdering.CaseSensitiveUcs2Identifier, nero.RecordOrdering);
        Assert.Equal(JolietPathTableOrdering.CaseSensitiveUcs2Identifier, nero.PathTableOrdering);

        JolietNamingProfile finalBuilder = AssertProfile(
            rules,
            new IsoMasteringIdentity(string.Empty, "FINALBUILDER 8", string.Empty),
            "FinalBuilder",
            "Level1", "Level2", "PunctuationElision", "SeparatorInsensitive", "NumericAlias", "OpaqueTildeAlias");
        Assert.Equal(JolietFileVersioning.Version1, finalBuilder.FileVersioning);
        Assert.Equal(JolietRecordOrdering.PreservePrimaryRecordOrder, finalBuilder.RecordOrdering);
        Assert.Equal(JolietPathTableOrdering.PreservePrimaryDirectoryOrder, finalBuilder.PathTableOrdering);

        JolietNamingProfile gear = AssertProfile(
            rules,
            new IsoMasteringIdentity("GEAR CD/DVD PREMASTERING", string.Empty, "GEAR SOFTWARE"),
            "GEAR",
            "Level1", "Level2", "PunctuationElision", "SeparatorInsensitive", "NumericAlias");
        Assert.Equal(JolietFileVersioning.None, gear.FileVersioning);
        Assert.Equal(JolietRecordOrdering.CaseInsensitiveUcs2Identifier, gear.RecordOrdering);
        Assert.Equal(JolietPathTableOrdering.PreservePrimaryDirectoryOrder, gear.PathTableOrdering);

        JolietNamingProfile magicIso = AssertProfile(
            rules,
            new IsoMasteringIdentity(string.Empty, string.Empty, "MagicISO V4.3 from GJPSoft"),
            "MagicISO",
            "Level1", "Level2", "PunctuationElision", "SeparatorInsensitive", "NumericAlias");
        Assert.Equal(JolietFileVersioning.None, magicIso.FileVersioning);

        Assert.Null(JolietNamingRuleService.FindMatch(
            rules,
            new IsoMasteringIdentity(string.Empty, "PRASSI PRIMO CD REP", string.Empty)));

        Assert.Null(JolietNamingRuleService.FindMatch(
            rules,
            new IsoMasteringIdentity("UNRELATED", "UNRELATED", "UNRELATED")));
    }

    private static JolietNamingProfile AssertProfile(
        JolietNamingRuleSet rules,
        IsoMasteringIdentity identity,
        string expectedName,
        params string[] expectedMethods)
    {
        JolietNamingProfile profile = Assert.IsType<JolietNamingProfile>(
            JolietNamingRuleService.FindMatch(rules, identity));

        Assert.Equal(expectedName, profile.Name);
        Assert.Equal(
            expectedMethods.Order(StringComparer.OrdinalIgnoreCase),
            profile.Methods.Order(StringComparer.OrdinalIgnoreCase));
        return profile;
    }

    private static EofSlackRuleSet LoadFreshEofDefaults()
    {
        string path = EofSlackRuleService.ExternalFilePath;
        byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;

        try
        {
            File.Delete(path);
            Assert.True(EofSlackRuleService.EnsureDefaultFileBesideExecutable(out string? error), error);
            return EofSlackRuleService.Load();
        }
        finally
        {
            Restore(path, original);
        }
    }

    private static JolietNamingRuleSet LoadFreshJolietDefaults()
    {
        string path = JolietNamingRuleService.ExternalFilePath;
        byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;

        try
        {
            File.Delete(path);
            Assert.True(JolietNamingRuleService.EnsureDefaultFileBesideExecutable(out string? error), error);
            return JolietNamingRuleService.Load();
        }
        finally
        {
            Restore(path, original);
        }
    }

    private static void Restore(string path, byte[]? original)
    {
        if (original is null)
            File.Delete(path);
        else
            File.WriteAllBytes(path, original);
    }
}
