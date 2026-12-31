namespace DumpToolbox.Core.Tests;

public sealed class JolietPathMatchingTests
{
    [Fact]
    public void Level1NamesCanOmitInternalStemDots()
    {
        const string source = "Edukacja/2+2_2.1a_pl_setup.exe";
        Assert.True(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(source, "EDUKACJA/2_2_21A_.EXE"));
        Assert.True(DicLogImportService.SourceJolietPathMatchesPrimaryEntry(source, "EDUKACJA/2_2_21A_.EXE"));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(source, "EDUKACJA/2_2_21A_.DLL"));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(source, "OTHER/2_2_21A_.EXE"));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(source, "EDUKACJA/2_2_21A_.EXE", ProfileWith("Level2")));
    }

    [Theory]
    [InlineData("Videos/Sam& Shara.bik", "VIDEOS/SAM&SH~1.BIK")]
    [InlineData("Videos/Rock'n Roll.bik", "VIDEOS/ROCK'N~1.BIK")]
    [InlineData("Videos/Cash$ Money.bik", "VIDEOS/CASH$M~1.BIK")]
    [InlineData("Sound/Trivia4CD", "SOUND/TRIVIA~1.")]
    [InlineData("Board/PegSolit/Hexadécimal_01.pgh\0", "BOARD/PEGSOLIT/HEXADÉ~1.PGH")]
    [InlineData("Board Games/Jürgen Bermann.htm", "BOARDG~1/JÜRGEN~1.HTM")]
    public void NumericShortAliasesAcceptValidPunctuation(string jolietPath, string primaryPath)
    {
        Assert.True(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(jolietPath, primaryPath));
        Assert.True(DicLogImportService.SourceJolietPathMatchesPrimaryEntry(jolietPath, primaryPath));
    }

    [Fact]
    public void NumericShortAliasesStillRejectDifferentPrefixes()
    {
        const string jolietPath = "Videos/Other Name.bik";
        const string primaryPath = "VIDEOS/SAM&SH~1.BIK";

        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(jolietPath, primaryPath));
        Assert.False(DicLogImportService.SourceJolietPathMatchesPrimaryEntry(jolietPath, primaryPath));
    }

    [Theory]
    [InlineData("Board/PegSolit/Hexadécimal_01.pgh\0", "BOARD/PEGSOLIT/HEXADÉ~1.PGH", true)]
    [InlineData("Board/PegSolit/Hexadecimal_01.pgh", "BOARD/PEGSOLIT/HEXADÉ~1.PGH", false)]
    [InlineData("Board/PegSolit/Hexadécimal_01.txt", "BOARD/PEGSOLIT/HEXADÉ~1.PGH", false)]
    [InlineData("Other/PegSolit/Hexadécimal_01.pgh", "BOARD/PEGSOLIT/HEXADÉ~1.PGH", false)]
    public void AccentedAliasPathRecheckAgreesWithSourceMatcher(string source, string primary, bool expected)
    {
        Assert.Equal(expected, SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(source, primary));
        Assert.Equal(expected, DicLogImportService.SourceJolietPathMatchesPrimaryEntry(source, primary));
        Assert.Equal(expected, DicLogImportService.MatchedJolietPathCanBeUsed(source, primary,
            "Joliet name projection -> DIC primary ISO9660 record + exact unique size", false));
        Assert.False(DicLogImportService.MatchedJolietPathCanBeUsed(source, primary, "exact size only", false));
    }

    [Fact]
    public void NumericShortAliasesRejectPunctuationOnlyPrefixes()
    {
        const string jolietPath = "Videos/Unrelated.bik";
        const string primaryPath = "VIDEOS/$$$$$$~1.BIK";

        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(jolietPath, primaryPath));
        Assert.False(DicLogImportService.SourceJolietPathMatchesPrimaryEntry(jolietPath, primaryPath));
    }

    [Fact]
    public void OpaqueTildeAliasesRequireExplicitMasteringProfile()
    {
        const string jolietPath = "DirectX/Apr2006_xinput_x86.cab";
        const string primaryPath = "DIRECTX/AP22B5~1.CAB";
        var profile = ProfileWith("OpaqueTildeAlias");

        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(jolietPath, primaryPath));
        Assert.True(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(jolietPath, primaryPath, profile));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(
            jolietPath, "DIRECTX/AP22B5~1.EXE", profile));
    }

    [Theory]
    [InlineData("Data/Ubisoft Game.exe", "DATA/UBI_0001.EXE")]
    [InlineData("Data/Ubisoft Game.exe", "DATA/UBI_000A.EXE")]
    [InlineData("Data/EC install cd movie01.mpg", "DATA/EC0_0004.MPG")]
    [InlineData("Data/EC install cd movie02.mpg", "DATA/EC0_0005.MPG")]
    [InlineData("Data/AB document.txt", "DATA/AB0_12AF.TXT")]
    [InlineData("Data/ZX report.dat", "DATA/ZX0_00FE.DAT")]
    public void HexOrdinalAliasesRequireExplicitMasteringProfile(string jolietPath, string primaryPath)
    {
        var profile = ProfileWith("HexOrdinalAlias");

        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(jolietPath, primaryPath));
        Assert.True(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(jolietPath, primaryPath, profile));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(
            "Data/Different Game.exe", primaryPath, profile));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(
            jolietPath, primaryPath.Replace("DATA/", "OTHER/"), profile));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(
            jolietPath, primaryPath + ".OTHER", profile));
    }

    private static JolietNamingProfile ProfileWith(params string[] methods) => new(
        "Test",
        "Test",
        "TEST",
        string.Empty,
        "*",
        methods.ToHashSet(StringComparer.OrdinalIgnoreCase));
}
