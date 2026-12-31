namespace DumpToolbox.Core.Tests;

public sealed class EasyCdZeroSystemUsePaddingTests
{
    [Theory]
    [InlineData("EASY CD CREATOR 4.2 (285)")]
    [InlineData("Easy CD Creator 5.0 (306)")]
    public void CompleteUniformPaddingEvidenceSelectsFormatterVariant(string application)
    {
        var identity = new IsoMasteringIdentity("", application, "Publisher");
        Assert.True(DicLogImportService.HasEasyCdZeroSystemUsePaddingEvidence(identity, 48, 48, false, true,
            [new byte[14], new byte[14], new byte[14], new byte[14]],
            [(new byte[14], new byte[14]), (new byte[14], new byte[14])]));
    }

    [Theory]
    [InlineData("different writer")]
    [InlineData("CD Bridge")]
    [InlineData("XA descriptor")]
    [InlineData("minimal descriptor")]
    [InlineData("nonzero descriptor padding")]
    [InlineData("unknown file tail")]
    [InlineData("different padding length")]
    [InlineData("semantic XA")]
    [InlineData("unknown parent role")]
    [InlineData("single directory")]
    [InlineData("too few files")]
    public void OtherPaddingAndIncompleteEvidenceRetainMinimalJolietRecords(string variation)
    {
        var identity = new IsoMasteringIdentity("", "EASY CD CREATOR 4.2 (285)", "");
        var files = new List<byte[]?> { new byte[14], new byte[14], new byte[14], new byte[14] };
        var dirs = new List<(byte[]? Self, byte[]? Parent)> { (new byte[14], new byte[14]), (new byte[14], new byte[14]) };
        int root = 48; bool xa = false, zeroDescriptor = true;
        switch (variation)
        {
            case "different writer": identity = identity with { ApplicationId = "NERO BURNING ROM" }; break;
            case "CD Bridge": identity = identity with { SystemId = "CD-RTOS CD-BRIDGE" }; break;
            case "XA descriptor": xa = true; break;
            case "minimal descriptor": root = 34; break;
            case "nonzero descriptor padding": zeroDescriptor = false; break;
            case "unknown file tail": files[0] = null; break;
            case "different padding length": files[0] = new byte[28]; break;
            case "semantic XA": files[0]![6] = (byte)'X'; files[0]![7] = (byte)'A'; break;
            case "unknown parent role": dirs[1] = (new byte[14], null); break;
            case "single directory": dirs.RemoveAt(1); break;
            case "too few files": files.RemoveAt(0); break;
        }
        Assert.False(DicLogImportService.HasEasyCdZeroSystemUsePaddingEvidence(identity, root, 48, xa, zeroDescriptor, files, dirs));
    }

    [Fact]
    public void ZeroPaddingOptInDoesNotChangeSemanticTailsOrTransferArbitraryPadding()
    {
        var zero = new byte[14];
        Assert.Null(DicLogImportService.GetSupplementarySystemUse(zero, false));
        var retained = DicLogImportService.GetSupplementarySystemUse(zero, true);
        Assert.Equal(zero, retained); Assert.NotSame(zero, retained);
        Assert.Null(DicLogImportService.GetSupplementarySystemUse(new byte[28], true));
        var xa = new byte[14]; xa[6] = (byte)'X'; xa[7] = (byte)'A'; xa[8] = 0xFF;
        Assert.Equal(xa, DicLogImportService.GetSupplementarySystemUse(xa, true));
        Assert.Equal(xa, DicLogImportService.GetSupplementarySystemUse(xa, false));
    }
}
