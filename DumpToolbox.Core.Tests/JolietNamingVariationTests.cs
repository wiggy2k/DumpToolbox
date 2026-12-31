using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class JolietNamingVariationTests
{
    [Fact]
    public void FocusedCeQuadratAttemptUsesFormatterRulesWithoutOtherLayoutVariations()
    {
        var preferred = JolietNamingVariations.PreferredCeQuadrat(null);
        Assert.Equal(JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier, preferred.RecordOrdering);
        Assert.Equal(JolietPathTableOrdering.CaseSensitiveUcs2Identifier, preferred.PathTableOrdering);
        Assert.True(preferred.AppendFileVersionSuffix);
        Assert.Equal(JolietNameShortening.Preserve, preferred.Shortening);
        Assert.False(preferred.TrimSpaces);
        Assert.Equal(JolietDirectoryAllocation.MasteringProfile, preferred.DirectoryAllocation);
        Assert.False(preferred.UsePrimaryIsoNames);
        Assert.False(preferred.PreservePrimaryIdentifierPadding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FocusedCeQuadratAttemptRespectsProfileAndProvenOrdering(bool geometry)
    {
        var profile = new JolietNamingProfile("test", "CeQuadrat", "", "CEQUADRAT", "*", new HashSet<string>(),
            JolietFileVersioning.None, JolietRecordOrdering.CaseInsensitiveUcs2Identifier,
            JolietPathTableOrdering.LowercaseFoldedUcs2Identifier);
        var preferred = JolietNamingVariations.PreferredCeQuadrat(profile,
            geometry ? JolietRecordOrdering.PreservePrimaryRecordOrder : null,
            geometry ? JolietPathTableOrdering.PreservePrimaryDirectoryOrder : null);
        Assert.False(preferred.AppendFileVersionSuffix);
        Assert.Equal(geometry ? JolietRecordOrdering.PreservePrimaryRecordOrder : profile.RecordOrdering, preferred.RecordOrdering);
        Assert.Equal(geometry ? JolietPathTableOrdering.PreservePrimaryDirectoryOrder : profile.PathTableOrdering, preferred.PathTableOrdering);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FormatterPolicyIsTriedFirstWithoutDroppingAlternatives(bool versioned)
    {
        var profile = new JolietNamingProfile("test", "formatter", "formatter", "", "*", new HashSet<string>(),
            versioned ? JolietFileVersioning.Version1 : JolietFileVersioning.None,
            JolietRecordOrdering.CaseInsensitiveUcs2Identifier, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier);
        var candidates = JolietNamingVariations.GetDistinctForNames([("file.txt", false)], true);
        var ranked = JolietNamingVariations.Prioritize(candidates, profile);
        Assert.Equal(candidates.Count, ranked.Count);
        Assert.True(candidates.ToHashSet().SetEquals(ranked));
        Assert.Equal(profile.RecordOrdering, ranked[0].RecordOrdering);
        Assert.Equal(profile.PathTableOrdering, ranked[0].PathTableOrdering);
        Assert.Equal(versioned, ranked[0].AppendFileVersionSuffix);
        Assert.Equal(JolietDirectoryAllocation.MasteringProfile, ranked[0].DirectoryAllocation);
        Assert.False(ranked[0].UsePrimaryIsoNames);
        var geometryRanked = JolietNamingVariations.Prioritize(candidates, profile,
            JolietRecordOrdering.PreservePrimaryRecordOrder, JolietPathTableOrdering.PreservePrimaryDirectoryOrder);
        Assert.Equal(JolietRecordOrdering.PreservePrimaryRecordOrder, geometryRanked[0].RecordOrdering);
        Assert.Equal(JolietPathTableOrdering.PreservePrimaryDirectoryOrder, geometryRanked[0].PathTableOrdering);
    }
    [Fact]
    public void PrimaryNameTrialsAreExplicitAndIncludeBothVersionChoices()
    {
        Assert.DoesNotContain(JolietNamingVariations.GetAll(),v=>v.UsePrimaryIsoNames);
        var candidates=JolietNamingVariations.GetDistinctForNames([("ALIAS~1.TXT",false)],includePrimaryIsoNames:true);
        Assert.Contains(candidates,v=>v.UsePrimaryIsoNames&&v.AppendFileVersionSuffix);
        Assert.Contains(candidates,v=>v.UsePrimaryIsoNames&&!v.AppendFileVersionSuffix);
        Assert.Contains(candidates,v=>!v.UsePrimaryIsoNames);
    }
    [Fact]
    public void CompatibilityOrderingFoldsWidthWithoutChangingNames()
    {
        var comparer = JolietNameComparers.CompatibilityCaseInsensitive;
        Assert.True(comparer.Compare("ＱＡ　右.htm", "おまけ.htm") < 0);
        Assert.Equal(0, comparer.Compare("ＱＡ", "qa"));
        Assert.True(JolietNameComparers.CompatibilityFilenameCaseInsensitive.Compare("QA.htm", "ＱＡ　右.htm") < 0);
        var variation = new JolietNamingVariation(JolietRecordOrdering.CompatibilityCaseInsensitiveIdentifier,
            JolietPathTableOrdering.PreservePrimaryDirectoryOrder, true, JolietNameShortening.Preserve, false);
        Assert.Equal("ＱＡ　右.htm", DicLogImportService.NormalizeJolietName("ＱＡ　右.htm", false, variation));
    }
    [Fact]
    public void SearchCoversEveryIndependentSupportedCombinationExactlyOnce()
    {
        var variations = JolietNamingVariations.GetAll();
        var genericRecords = Enum.GetValues<JolietRecordOrdering>().Where(r => r != JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder).ToArray();
        var genericTables = Enum.GetValues<JolietPathTableOrdering>().Where(t => t != JolietPathTableOrdering.PreservePrimaryRecordDirectoryOrder).ToArray();
        int expected = genericRecords.Length * genericTables.Length * 2 *
            Enum.GetValues<JolietNameShortening>().Length * 2 * 2 * 2 * Enum.GetValues<JolietDirectoryAllocation>().Length * 2 * 2 * 2;
        Assert.Equal(expected, variations.Count);
        Assert.Equal(expected, variations.Distinct().Count());
        foreach (var allocation in Enum.GetValues<JolietDirectoryAllocation>())
            Assert.Contains(variations, v => v.DirectoryAllocation == allocation &&
                v.AllocateDirectoriesDepthFirst == (allocation == JolietDirectoryAllocation.ContiguousDepthFirst));
        Assert.DoesNotContain(variations, v => v.RecordOrdering == JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder || v.PathTableOrdering == JolietPathTableOrdering.PreservePrimaryRecordDirectoryOrder);
        foreach (var records in genericRecords)
        foreach (var tables in genericTables)
        foreach (bool versions in new[] { false, true })
        foreach (var shortening in Enum.GetValues<JolietNameShortening>())
        foreach (bool trim in new[] { false, true })
            Assert.Contains(new JolietNamingVariation(records, tables, versions, shortening, trim), variations);
    }

    [Fact]
    public void LittleEndianByteOrderingDoesNotChangeStoredNames()
    {
        var comparer = JolietNameComparers.LittleEndianUcs2ByteOrder;
        Assert.True(comparer.Compare("\u7206Folder", "Autorun.inf") < 0);
        Assert.True(StringComparer.Ordinal.Compare("\u7206Folder", "Autorun.inf") > 0);
        Assert.True(comparer.Compare("A", "AA") < 0);
        Assert.True(comparer.Compare("\u0101", "\u0201") < 0);
    }

    [Theory]
    [InlineData(JolietNameShortening.Preserve, 70)]
    [InlineData(JolietNameShortening.Limit64, 64)]
    [InlineData(JolietNameShortening.Limit65, 65)]
    public void ExplicitNameLengthChoiceOverridesDefaultForFilesAndDirectories(JolietNameShortening shortening, int expectedLength)
    {
        var variation = new JolietNamingVariation(JolietRecordOrdering.PreservePrimaryRecordOrder,
            JolietPathTableOrdering.PreservePrimaryDirectoryOrder, true, shortening, false);
        string name = new('a', 70);
        Assert.Equal(expectedLength, DicLogImportService.NormalizeJolietName(name, false, variation).Length);
        Assert.Equal(expectedLength, DicLogImportService.NormalizeJolietName(name, true, variation).Length);
    }

    [Fact]
    public void SpaceHandlingIsIndependentOfShorteningAndVersioning()
    {
        var variation = new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveUcs2Identifier,
            JolietPathTableOrdering.CaseInsensitiveUcs2Identifier, false, JolietNameShortening.Preserve, false);
        Assert.Equal(" name ", DicLogImportService.NormalizeJolietName(" name ", false, variation));
        Assert.Equal("name", DicLogImportService.NormalizeJolietName(" name ", false, variation with { TrimSpaces = true }));
    }
}
