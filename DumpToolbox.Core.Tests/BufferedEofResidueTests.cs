namespace DumpToolbox.Core.Tests;

public sealed class BufferedEofResidueTests
{
    [Theory]
    [InlineData(960, 948)]
    [InlineData(41, -55)]
    [InlineData(1804, 1804)]
    public void CachedSectorOffsetsPreservePayloadAndUseInitializedXaPrefix(int eof, int sourceOffset)
    {
        var source = new byte[2352]; var target = Enumerable.Repeat((byte)0xA5, 2352).ToArray();
        new Random(11).NextBytes(source); byte[] original = (byte[])target.Clone();
        byte[] expected = (byte[])target.Clone();
        for (int n = eof; n < 2048; n++)
        {
            int cached = sourceOffset + n - eof;
            expected[24 + n] = cached >= -8 ? source[24 + cached] : (byte)0;
        }
        SkeletonResurrectionService.CopyBufferedEofResidue(source, target, 24, 24, eof, sourceOffset);
        Assert.Equal(expected, target);
        Assert.Equal(original.AsSpan(24, eof).ToArray(), target.AsSpan(24, eof).ToArray());
    }
}
