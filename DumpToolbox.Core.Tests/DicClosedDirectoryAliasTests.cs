namespace DumpToolbox.Core.Tests;
public sealed class DicClosedDirectoryAliasTests
{
    [Fact]
    public void UnicodeFileLeavesProjectDeterministicallyButInvalidUcs2AndUnicodeDirectoriesDecline()
    {
        Assert.Equal(new[] { "_______.TXT" }, DicForwardIsoAliasRecoveryService.AllocateFileAliases(["Справка.txt"]));
        Assert.Null(DicForwardIsoAliasRecoveryService.AllocateFileAliases(["Bad\ud800.txt"]));
        Assert.Null(DicForwardIsoAliasRecoveryService.AllocateFileAliases(["Bad:name.txt"]));
        Assert.Null(DicForwardIsoAliasRecoveryService.AllocateClosedDirectoryAliases(["Справка"]));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiteralOccupiedDirectoryAndOneLongSiblingCloseIndependentOfEnumeration(bool reverse)
    {
        string[] sources = reverse ? ["ScriptSources", "SCRIPTSO", "Other"] : ["SCRIPTSO", "ScriptSources", "Other"];
        var aliases = DicForwardIsoAliasRecoveryService.AllocateClosedDirectoryAliases(sources);
        Assert.NotNull(aliases);
        Assert.Equal("SCRIPTSO", aliases[Array.IndexOf(sources, "SCRIPTSO")]);
        Assert.Equal("SCRIPTS2", aliases[Array.IndexOf(sources, "ScriptSources")]);
        Assert.Equal("OTHER", aliases[2]);
    }
    [Theory]
    [InlineData("ScriptSourceBlue", "ScriptSourceGreen")]
    [InlineData("SCRIPTSO", "ScriptSources", "ScriptSourceExtra")]
    [InlineData("SCRIPTSO", "ScriptSources", "SCRIPTS2")]
    [InlineData("SCRIPTSO", "scriptso")]
    [InlineData("SCRIPT_S", "Script.Sources")]
    public void IncompleteOrCompetingDirectoryAllocatorDoesNotGuess(params string[] sources)
        => Assert.Null(DicForwardIsoAliasRecoveryService.AllocateClosedDirectoryAliases(sources));
}

