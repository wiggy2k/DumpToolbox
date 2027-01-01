namespace DumpToolbox.Core.Tests;

public sealed class FindCrcsPregapSelectionTests
{
    [Theory]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, true)]
    public async Task EligibleCueRespectsImportAndManualSelection(
        bool selected, bool imported, bool edgeRecovery, bool expected)
    {
        var cue = await Analyze("MODE2/2352", "AUDIO", "INDEX 00 00:00:00", "00:02:00");
        Assert.True(cue.SupportsTrack2PregapRecovery);
        Assert.Equal(expected, cue.ShouldEnableTrack2PregapRecovery(selected, imported, edgeRecovery));
    }

    [Theory]
    [InlineData("AUDIO", "AUDIO", "INDEX 00 00:00:00", "00:02:00")]
    [InlineData("AUDIO", "MODE1/2352", "INDEX 00 00:00:00", "00:02:00")]
    [InlineData("MODE1/2352", "MODE1/2352", "INDEX 00 00:00:00", "00:02:00")]
    [InlineData("MODE1/2352", "AUDIO", "PREGAP 00:02:00", "00:00:00")]
    [InlineData("MODE2/2352", "AUDIO", "", "00:02:00")]
    [InlineData("MODE2/2352", "AUDIO", "INDEX 00 00:00:00", "00:00:00")]
    public async Task IneligibleImportCannotInheritPregapSelection(
        string first, string second, string gap, string index)
    {
        var cue = await Analyze(first, second, gap, index);
        Assert.False(cue.SupportsTrack2PregapRecovery);
        Assert.False(cue.ShouldEnableTrack2PregapRecovery(false, true, true));
        Assert.False(cue.ShouldEnableTrack2PregapRecovery(true, true, true));
    }

    [Fact]
    public async Task OneStoredFrameIsEnoughAndLaterRefreshPreservesSelection()
    {
        var cue = await Analyze("MODE1/2352", "AUDIO", "INDEX 00 00:00:00", "00:00:01");
        bool selected = cue.ShouldEnableTrack2PregapRecovery(false, true, true);
        Assert.True(selected);
        Assert.True(cue.ShouldEnableTrack2PregapRecovery(selected, false, true));
    }

    private static Task<CueSheetAnalysis> Analyze(string first, string second, string gap, string index) =>
        new CueSheetAnalysisService().AnalyzeTextAsync($"""
            FILE "data.bin" BINARY
              TRACK 01 {first}
                INDEX 01 00:00:00
            FILE "second.bin" BINARY
              TRACK 02 {second}
                {gap}
                INDEX 01 {index}
            """, "disc.cue");
}
