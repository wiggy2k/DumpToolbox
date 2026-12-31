using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class JolietOrderingCandidateTests
{
    [Theory]
    [InlineData("stem", true)]
    [InlineData("case only", false)]
    [InlineData("wrong order", false)]
    [InlineData("renamed witness", false)]
    public void AsciiStemOrderNeedsLoggedPunctuationDistinction(string scenario, bool expected)
    {
        string[] names = scenario == "case only" ? ["alpha.txt", "Beta.txt", "gamma.txt"] : ["CHESS.APS", "CHESS.C", "CHESS-16.MAK"];
        var records = names.Select((n, p) => (Order:p, Name:n, PrimaryName:(string?)n.ToUpperInvariant())).ToArray();
        if (scenario == "wrong order") (records[0].Order, records[2].Order) = (2, 0);
        if (scenario == "renamed witness") records[2].PrimaryName = "CHESS_16.MAK";
        Assert.Equal(expected, DicLogImportService.HasCompatibilityFilenameOrderingEvidence(new("", "", ""),
            false, true, true, [records]));
    }
    [Theory]
    [InlineData("none", true)]
    [InlineData("incomplete", false)]
    [InlineData("XA", false)]
    [InlineData("named writer", false)]
    [InlineData("wrong order", false)]
    [InlineData("missing alias", false)]
    public void CompatibilityFilenameOrderRequiresIndependentLoggedDistinctions(string obstacle, bool expected)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var encoding = System.Text.Encoding.GetEncoding(932);
        string[] names = ["HELP.HTML", "image.jpg", "QA.htm", "ＱＡ　右.htm", "おまけ.htm", "おまけ　右.htm"];
        var records = names.Select((n, p) => (Order:p, Name:n, PrimaryName:(string?)System.Text.Encoding.Latin1.GetString(encoding.GetBytes(n.ToUpperInvariant())))).ToArray();
        if (obstacle == "wrong order") (records[2], records[3]) = ((3, records[2].Name, records[2].PrimaryName), (2, records[3].Name, records[3].PrimaryName));
        if (obstacle == "missing alias") records[3].PrimaryName = null;
        var identity = new IsoMasteringIdentity("", obstacle == "named writer" ? "Known writer" : "", "");
        Assert.Equal(expected, DicLogImportService.HasCompatibilityFilenameOrderingEvidence(identity, obstacle == "XA", true,
            obstacle != "incomplete", [records]));
    }
    [Fact]
    public void DirectoryGroupingUsesLowercaseFoldInsideEachGroupWithoutRenaming()
    {
        var records=new[]{(Name:"AutoRun.INF",Directory:false,Order:0),(Name:"Zahlen",Directory:true,Order:1),
            (Name:"tools",Directory:true,Order:2),(Name:"_param",Directory:true,Order:3),(Name:"_readme",Directory:false,Order:4)};
        var comparer=JolietOrderingCandidates.GetIdentifierComparer(JolietRecordOrdering.DirectoriesFirstLowercaseFoldedUcs2Identifier)!;
        var ordered=JolietOrderingCandidates.OrderRecords(records,comparer,r=>r.Directory,r=>r.Name,r=>r.Order);
        Assert.Equal(new[]{"_param","tools","Zahlen","_readme","AutoRun.INF"},ordered.Select(r=>r.Name));
    }
    [Theory]
    [InlineData(JolietRecordOrdering.CaseSensitiveUcs2Identifier)]
    [InlineData(JolietRecordOrdering.CaseInsensitiveUcs2Identifier)]
    [InlineData(JolietRecordOrdering.PreservePrimaryRecordOrder)]
    [InlineData(JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier)]
    [InlineData(JolietRecordOrdering.LowercaseFoldedUcs2Identifier)]
    public void AlternativesTryEveryOtherSupportedOrdering(JolietRecordOrdering defaultOrdering)
    {
        IReadOnlyList<JolietRecordOrdering> alternatives =
            JolietOrderingCandidates.GetAlternatives(defaultOrdering);

        Assert.DoesNotContain(defaultOrdering, alternatives);
        var generic = Enum.GetValues<JolietRecordOrdering>().Where(value => value != JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder).ToArray();
        Assert.Equal(generic.Count(value => value != defaultOrdering), alternatives.Count);
        Assert.Equal(alternatives.Count, alternatives.Distinct().Count());
        Assert.Equal(
            generic.Where(value => value != defaultOrdering).ToHashSet(),
            alternatives.ToHashSet());
    }

    [Fact]
    public void CaseInsensitiveAlternativeReproducesAlfabeRecordOrder()
    {
        string[] reconstructed = { "ABC.ICO", "ABC.a6e", "ABC.exe" };
        IComparer<string> comparer = Assert.IsAssignableFrom<IComparer<string>>(
            JolietOrderingCandidates.GetIdentifierComparer(
                JolietRecordOrdering.CaseInsensitiveUcs2Identifier));

        string[] ordered = reconstructed.OrderBy(value => value, comparer).ToArray();

        Assert.Equal(new[] { "ABC.a6e", "ABC.exe", "ABC.ICO" }, ordered);
    }

    [Fact]
    public void EverySupportedOrderingHasAReadableLogName()
    {
        foreach (JolietRecordOrdering ordering in Enum.GetValues<JolietRecordOrdering>())
            Assert.False(string.IsNullOrWhiteSpace(JolietOrderingCandidates.GetDisplayName(ordering)));
    }

    [Fact]
    public void LowercaseFoldPlacesUnderscoresBeforeLettersWithoutRenaming()
    {
        string[] names = ["Beta.dat", "_setup.dll", "alpha", "_INST.EX_"];
        var comparer = JolietOrderingCandidates.GetIdentifierComparer(JolietRecordOrdering.LowercaseFoldedUcs2Identifier)!;
        Assert.Equal(new[] { "_INST.EX_", "_setup.dll", "alpha", "Beta.dat" }, names.OrderBy(n => n, comparer));
        Assert.True(comparer.Compare("_setup.dll", "alpha") < 0);
        Assert.True(StringComparer.OrdinalIgnoreCase.Compare("_setup.dll", "alpha") > 0);
        Assert.Equal(0, comparer.Compare("MiXeD", "mixed"));
        var variation = new JolietNamingVariation(JolietRecordOrdering.LowercaseFoldedUcs2Identifier,
            JolietPathTableOrdering.LowercaseFoldedUcs2Identifier, true, JolietNameShortening.Preserve, false);
        Assert.Equal("_INST.EX_", DicLogImportService.NormalizeJolietName("_INST.EX_", false, variation));
    }
}
