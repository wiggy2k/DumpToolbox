namespace DumpToolbox.Core.Tests;

public sealed class EasyCdCreatorExtensionOrderTests
{
    [Fact]
    public void SortsExtensionsWithinPrimaryStemWithoutMovingOtherRecords()
    {
        string?[] names = ["MODULE.JS;1", null, "OTHER.TXT;1", "MODULE.CSS;1", "MODULE~1.BOO;1"];
        Assert.Equal(new[] { 3, 1, 2, 0, 4 }, DicLogImportService.GetPrimaryExtensionOrder(names));
    }

    [Fact]
    public void KeepsDifferentPrimaryAliasesSeparateEvenWhenJolietStemsWouldMatch()
    {
        string?[] names = ["DRAWIN~1.MAX;1", "DRAWIN~2.GMA;1", "DRAWIN~1.TGA;1"];
        Assert.Equal(new[] { 0, 1, 2 }, DicLogImportService.GetPrimaryExtensionOrder(names));
    }

    [Fact]
    public void KeepsAlreadyOrderedGroupsAndDuplicateExtentRecordsStable()
    {
        string?[] names = ["A.CSS;1", "A.CSS;1", "A.JS;1", "NOEXT;1"];
        Assert.Equal(new[] { 0, 1, 2, 3 }, DicLogImportService.GetPrimaryExtensionOrder(names));
    }
}
