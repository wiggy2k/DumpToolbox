namespace DumpToolbox.Core.Tests;

public sealed class DicCombinedMetadataTests
{
    [Fact]
    public void CombinedCrcFindsAResultNeitherIndependentChangeCanMatch()
    {
        byte[] baseline = Enumerable.Range(0, 8000).Select(n => (byte)n).ToArray();
        var joliet = new ImageBytePatch(40, baseline.AsSpan(40, 8).ToArray(), new byte[8]);
        var footer = new ImageBytePatch(7900, baseline.AsSpan(7900, 12).ToArray(), new byte[12]);
        byte[] expected = (byte[])baseline.Clone();
        joliet.Replacement.CopyTo(expected, 40); footer.Replacement.CopyTo(expected, 7900);
        var crc = new ImageCrc32Patches(baseline.Length, Crc32.Compute(baseline));
        Assert.NotEqual(Crc32.Compute(expected), crc.Calculate([joliet]));
        Assert.NotEqual(Crc32.Compute(expected), crc.Calculate([footer]));
        Assert.True(DicCombinedMetadata.TryCombine([joliet], [footer], out var combined));
        Assert.Equal(Crc32.Compute(expected), crc.Calculate(combined));
        Assert.True(DicCombinedMetadata.TryCombine([joliet], [], out var noFooter));
        Assert.Single(noFooter);
    }

    [Fact]
    public void RejectsFooterThatOverlapsJolietOrChangesImageLength()
    {
        Assert.False(DicCombinedMetadata.TryCombine([new(10, new byte[8], new byte[8])],
            [new(14, new byte[8], new byte[8])], out _));
        Assert.False(DicCombinedMetadata.TryCombine([], [new(10, new byte[8], new byte[9])], out _));
    }
}
