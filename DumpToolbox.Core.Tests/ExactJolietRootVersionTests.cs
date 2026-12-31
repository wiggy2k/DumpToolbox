namespace DumpToolbox.Core.Tests;

public sealed class ExactJolietRootVersionTests
{
    [Theory]
    [InlineData(398, 414, 398, true, false)]
    [InlineData(450, 470, 450, true, false)]
    [InlineData(414, 414, 398, true, true)]
    [InlineData(470, 470, 450, true, true)]
    public void PreciseCapturedLengthSelectsOnePolicy(long logged, long versioned, long unversioned, bool captured, bool expected)
        => Assert.Equal(expected, DicLogImportService.SelectVersioningFromExactRootLength(logged, versioned, unversioned, captured));

    [Theory]
    [InlineData(398, 414, 398, false)]
    [InlineData(2048, 2048, 2048, true)]
    [InlineData(398, 398, 398, true)]
    [InlineData(400, 414, 398, true)]
    [InlineData(0, 414, 398, true)]
    public void AmbiguousRoundedOrUncapturedLengthsDoNotSelect(long logged, long versioned, long unversioned, bool captured)
        => Assert.Null(DicLogImportService.SelectVersioningFromExactRootLength(logged, versioned, unversioned, captured));
}
