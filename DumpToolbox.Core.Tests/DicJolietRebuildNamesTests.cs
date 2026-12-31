namespace DumpToolbox.Core.Tests;

public sealed class DicJolietRebuildNamesTests
{
    [Theory]
    [InlineData(false, false, "/Provided Disc.cd3")]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    public void RootEmptyIdentityDoesNotNeedANonemptyRootAnchor(bool extraSource, bool extraRecord, string? expected)
    {
        var entry = new SkeletonContentEntry("/OPAQUE~1.CD3", 50, 0, null, null);
        SkeletonContentEntry[] entries = extraRecord ? [entry, entry with { Path = "/OTHER~1.CD3" }] : [entry];
        string[] paths = extraSource ? ["/Provided Disc.cd3", "/Other Disc.cd3"] : ["/Provided Disc.cd3"];
        Assert.Equal(expected, DicLogImportService.TryResolveZeroLengthJolietPath(entry.Path, entries,
            new Dictionary<string, SkeletonSourceMatch>(), paths));
    }

    [Theory]
    [InlineData(false, false, false, "/Readable/Child/Provided empty.txt")]
    [InlineData(true, false, false, null)]
    [InlineData(false, true, false, null)]
    [InlineData(false, false, true, null)]
    public void EmptyOnlyChildUsesUniqueResidualNameAfterParentProof(bool extraSource, bool extraRecord, bool wrongParent, string? expected)
    {
        var entry = new SkeletonContentEntry("/SHORT/CHILD/OPAQUE~1.TXT", 50, 0, null, null);
        var anchor = new SkeletonContentEntry("/SHORT/ANCHOR.DAT", 51, 1, null, null);
        var matches = new Dictionary<string, SkeletonSourceMatch> { [anchor.Path] = new(anchor, "unused", "", false,
            "Joliet path -> DIC primary ISO9660 record + exact size", "Readable/anchor.dat") };
        SkeletonContentEntry[] entries = extraRecord ? [entry, anchor, entry with { Path = "/SHORT/CHILD/OTHER~1.TXT" }] : [entry, anchor];
        string[] paths = wrongParent ? ["/Readable/Other/Provided empty.txt"] : extraSource
            ? ["/Readable/Child/Provided empty.txt", "/Readable/Child/Other empty.txt"] : ["/Readable/Child/Provided empty.txt"];
        Assert.Equal(expected, DicLogImportService.TryResolveZeroLengthJolietPath(entry.Path, entries, matches, paths));
    }

    [Theory]
    [InlineData("Quarterly status report.mp4", "/QUARTERL.MP4", true)]
    [InlineData("Marketing plans/year end#.txt", "/MARKETIN/YEAREND.TXT", true)]
    [InlineData("Quarterly status report.mp4", "/UNRELATE.MP4", false)]
    public void RevalidatesTheSameElisionThenLevelOneProjectionAsTheScanner(string source, string primary, bool expected)
    {
        Assert.Equal(expected, DicLogImportService.MatchedJolietPathCanBeUsed(source, primary,
            "Joliet path -> DIC primary ISO9660 record + exact size", false));
        Assert.False(DicLogImportService.MatchedJolietPathCanBeUsed(source, primary, "Unproven source", false));
    }

    [Theory]
    [InlineData("/Long folder/name", "/SHORT/NAME.", "/Long folder/name.")]
    [InlineData("/Long folder/name", "/SHORT/NAME..", "/Long folder/name..")]
    [InlineData("/Long folder/name.", "/SHORT/NAME.", "/Long folder/name.")]
    [InlineData("/Long folder/name", "/SHORT/NAME~1.", "/Long folder/name")]
    [InlineData("/Long folder/other", "/SHORT/NAME.", "/Long folder/other")]
    public void TrailingDotRestorationRequiresLoggedLiteralBasename(string candidate, string primary, string expected)
        => Assert.Equal(expected, DicLogImportService.RestoreLoggedLiteralTrailingDots(candidate, primary));
    [Theory]
    [InlineData("NAME", "NAME IS LONG", "NAME IS LONG")]
    [InlineData("HASH~7D.", "Name with spaces", "Name with spaces")]
    public void UniqueZeroByteIdentityRequiresProvenParent(string primaryLeaf, string sourceLeaf, string expected)
    {
        var zero = new SkeletonContentEntry("/SHORT/" + primaryLeaf, 50, 0, null, null);
        var anchor = new SkeletonContentEntry("/SHORT/ANCHOR.DAT", 51, 3, null, null);
        var matches = new Dictionary<string, SkeletonSourceMatch>
        {
            [anchor.Path] = new(anchor, "unused", "", false,
                "Joliet path -> DIC primary ISO9660 record + exact size", "Long folder/anchor.dat")
        };
        Assert.Equal("/Long folder/" + expected, DicLogImportService.TryResolveZeroLengthJolietPath(
            zero.Path, [zero, anchor], matches, ["/Long folder/" + sourceLeaf]));
        Assert.Null(DicLogImportService.TryResolveZeroLengthJolietPath(
            zero.Path, [zero, anchor], new Dictionary<string, SkeletonSourceMatch>(), ["/Long folder/" + sourceLeaf]));
        Assert.Null(DicLogImportService.TryResolveZeroLengthJolietPath(
            zero.Path, [zero, anchor], matches, ["/Other folder/" + sourceLeaf]));
    }

    [Fact]
    public void MultipleResidualZeroByteNamesStayUnresolved()
    {
        var zero = new SkeletonContentEntry("/DIR/HASH~7D.", 50, 0, null, null);
        var anchor = new SkeletonContentEntry("/DIR/ANCHOR.DAT", 51, 3, null, null);
        var matches = new Dictionary<string, SkeletonSourceMatch>
        {
            [anchor.Path] = new(anchor, "unused", "", false,
                "Joliet path -> DIC primary ISO9660 record + exact size", "dir/anchor.dat")
        };
        Assert.Null(DicLogImportService.TryResolveZeroLengthJolietPath(zero.Path, [zero, anchor], matches,
            ["/dir/name one", "/dir/name two"]));
    }
    [Theory]
    [InlineData(60, 60, false, false)]
    [InlineData(60, 60, true, true)]
    [InlineData(60, 62, true, false)]
    [InlineData(60, 58, false, true)]
    public void DirectoryPackingReservesTerminatorOnlyWhenRequested(int length, int remaining, bool reserve, bool expected)
        => Assert.Equal(expected, DicLogImportService.JolietRecordNeedsNextSector(length, remaining, reserve));

    [Fact]
    public void ProvenLevelOneRanksSupplyLongNamesWithoutForcing()
    {
        Assert.True(DicLogImportService.MatchedJolietPathCanBeUsed("games/chameleon_cool.tbv", "/games/chamele3.tbv",
            "Joliet Level-1 collision directory: source lexical rank -> DIC extent rank + exact per-pair size", false));
        Assert.False(DicLogImportService.MatchMethodProvesJolietIdentity("Joliet unverified rank candidate"));
    }
    [Fact]
    public void SuppliedJolietNamesPreserveTrailingSpacesAndExtendedFileLength()
    {
        Assert.Equal("Folder ", DicLogImportService.NormalizeJolietName("Folder ", true));
        string fileName = new string('a', 61) + ".htm";
        Assert.Equal(fileName, DicLogImportService.NormalizeJolietName(fileName, false));
        Assert.Equal(fileName, DicLogImportService.NormalizeJolietName(fileName + ";1", false));
        Assert.Equal(new string('a', 64), DicLogImportService.NormalizeJolietName(new string('a', 70), true));
    }

    [Fact]
    public void EmptyDirectoryCollisionFamilyRequiresCompleteContiguousSourceNames()
    {
        string prefix = new string('a', 61);
        string[] names = [prefix + "xyz", prefix + "(2)", prefix + "(1)"];
        Assert.Equal(prefix + "xyz", DicLogImportService.SelectEmptyDirectorySourceName("AAAAAA~1", names));
        Assert.Equal(prefix + "(1)", DicLogImportService.SelectEmptyDirectorySourceName("AAAAAA~2", names));
        Assert.Equal(prefix + "(2)", DicLogImportService.SelectEmptyDirectorySourceName("AAAAAA~3", names));
        Assert.Null(DicLogImportService.SelectEmptyDirectorySourceName("AAAAAA~4", names));
        Assert.Null(DicLogImportService.SelectEmptyDirectorySourceName("AAAAAA~2", [prefix + "xyz", prefix + "(2)"]));
        Assert.Null(DicLogImportService.SelectEmptyDirectorySourceName("AAAAAA~2", [prefix + "xyz", new string('b', 61) + "(1)"]));
    }
}
