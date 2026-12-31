namespace DumpToolbox.Core.Tests;

public sealed class RecordNowOrdinalPathTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recordnow-ordinal-" + Guid.NewGuid().ToString("N"));
    public RecordNowOrdinalPathTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);
    private void FileAt(string relative)
    {
        string path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, relative);
    }

    [Theory]
    [InlineData("STOMP RECORDNOW MAX - BUILD 4.5.000", true, false)]
    [InlineData("PIONEER RECORDNOW DX - BUILD 4.5.000", true, false)]
    [InlineData("VERITAS RECORDNOW DX - BUILD 4.5.000", true, false)]
    [InlineData("PIONEER RECORDNOW MAX - BUILD 4.5.000", true, false)]
    [InlineData("SONIC RECORDNOW DX - BUILD 4.5.000", true, false)]
    [InlineData("SONIC RECORDNOW MAX - BUILD 4.60.000", false, true)]
    [InlineData("VERITAS RECORDNOW DX - BUILD 4.60.000", false, true)]
    [InlineData("PIONEER RECORDNOW MAX - BUILD 4.60.000", false, true)]
    [InlineData("STOMP RECORDNOW DX - BUILD 4.60.000", false, true)]
    [InlineData("primodvd 2.0.753", true, false)]
    [InlineData("PRIMOSDK 1.0.281", true, false)]
    [InlineData("STOMP RECORDNOW MAX - BUILD 4.50.000", false, false)]
    [InlineData("SONIC RECORDNOW MAX - BUILD 4.60.001", false, false)]
    [InlineData("Publisher SONIC RECORDNOW MAX - BUILD 4.60.000", false, false)]
    [InlineData("Publisher PIONEER RECORDNOW DX - BUILD 4.5.000", false, false)]
    [InlineData("PIONEER RECORDNOW DX - BUILD 4.5.001", false, false)]
    [InlineData("", false, false)]
    public void WriterBuildSelectsOnlyItsProvenNormalisation(string application, bool literal, bool shortPrefix)
    {
        var policy = SkeletonResurrectionService.HexOrdinalWriterPolicy(new("", application, ""));
        Assert.Equal(literal, policy.LiteralSpacePrefix); Assert.Equal(shortPrefix, policy.AllowShortPrefix);
    }

    [Theory]
    [InlineData("UK0_0003.PDF", true)]
    [InlineData("UKA_0003.PDF", false)]
    [InlineData("UK0_0002.PDF", false)]
    public void LiteralSpacePrefixStillRequiresTheExactSiblingCounter(string alias, bool expected)
    {
        FileAt("GERMAN guide.pdf"); FileAt("Spa and ITA guide.pdf"); FileAt("Uk and Fr guide.pdf");
        Assert.Equal(expected, SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root,
            "Uk and Fr guide.pdf", alias, primoLiteralPrefix: true));
    }

    [Fact]
    public void OrdinaryFilteredPrefixIsUnchangedForOtherWriters()
    {
        FileAt("GERMAN guide.pdf"); FileAt("Spa and ITA guide.pdf"); FileAt("Uk and Fr guide.pdf");
        Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root, "Uk and Fr guide.pdf", "UK0_0003.PDF"));
        Assert.True(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root, "Uk and Fr guide.pdf", "UKA_0003.PDF"));
    }

    [Theory]
    [InlineData("CO_0002.ZIP", true)]
    [InlineData("COM_0002.ZIP", true)]
    [InlineData("C_0002.ZIP", false)]
    [InlineData("CO_0003.ZIP", false)]
    [InlineData("XX_0002.ZIP", false)]
    [InlineData("CO_0002.EXE", false)]
    public void WidthComesFromTheLoggedAliasWithoutRelaxingItsCounterOrExtension(string target, bool expected)
    {
        FileAt("autorun.inf"); FileAt("compressed.zip"); FileAt("lotrbfme_inst.exe");
        Assert.Equal(expected, SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root,
            "compressed.zip", target, allowShortPrefix: true));
    }

    [Fact]
    public void ShortPrefixIsNotEnabledByDefault()
    {
        FileAt("autorun.inf"); FileAt("compressed.zip");
        Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root, "compressed.zip", "CO_0002.ZIP"));
    }

    [Fact]
    public void MixedNativeWidthsAndDirectoriesShareTheCompleteSiblingOrder()
    {
        FileAt("autorun.inf"); FileAt("compressed.zip"); FileAt("lotrbfme_inst.exe");
        for (int n = 1; n <= 8; n++) FileAt($"movies/{n:000}.vp6");
        FileAt("movies/504_with_alpha.vp6");
        Assert.True(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root, "compressed.zip", "CO_0002.ZIP", allowShortPrefix: true));
        Assert.True(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root, "movies/504_with_alpha.vp6", "MOVIES/504_0009.VP6", allowShortPrefix: true));
        // The directory is a sibling too; it must participate in root counters.
        Assert.True(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root, "movies/504_with_alpha.vp6", "MOV_0004/504_0009.VP6", allowShortPrefix: true));
        Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(_root, "movies/504_with_alpha.vp6", "MOV_0003/504_0009.VP6", allowShortPrefix: true));
    }

    [Fact]
    public void NewTrustTagRetainsTheExistingIdentityValidationPath()
        => Assert.True(DicLogImportService.MatchMethodProvesJolietIdentity("DICSimulator NATIVE_WIDTH_HEX_ORDINAL_PATH_CHAIN"));
}
