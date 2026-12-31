namespace DumpToolbox.Core.Tests;

public sealed class PrimaryDirectoryNumberingTests
{
    [Fact]
    public void CompleteLoggedOrderCanPlaceCousinsIndependentlyOfParentOrder()
    {
        // A precedes B, but B's child precedes A's child in the logged table.
        (long?, long?)[] breadthFirst = [(20, null), (21, 20), (22, 20), (23, 21), (24, 22)];
        var actual = DicLogImportService.GetCompletePrimaryDirectoryOrder(breadthFirst, [20, 21, 22, 24, 23]);
        Assert.NotNull(actual);
        Assert.Equal([0, 1, 2, 4, 3], actual);
    }

    [Fact]
    public void IncompleteOrInvalidPrimaryEvidenceRetainsExistingWalk()
    {
        (long?, long?)[] tree = [(20, null), (21, 20), (22, 21)];
        Assert.Null(DicLogImportService.GetCompletePrimaryDirectoryOrder(tree, [20, 21]));
        Assert.Null(DicLogImportService.GetCompletePrimaryDirectoryOrder(tree, [20, 21, 21]));
        Assert.Null(DicLogImportService.GetCompletePrimaryDirectoryOrder(tree, [20, 22, 21]));
        Assert.Null(DicLogImportService.GetCompletePrimaryDirectoryOrder(tree, [20, 21, 23]));
    }
}
