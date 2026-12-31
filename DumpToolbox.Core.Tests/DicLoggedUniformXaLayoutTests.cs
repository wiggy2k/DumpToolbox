using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicLoggedUniformXaLayoutTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(132)]
    [InlineData(255)]
    public void CompleteNativeXaSuffixesAndZeroPaddingSelectOneSharedModel(byte number)
    {
        var (inspection, known) = Create(number);
        Assert.True(DicLoggedUniformXaLayout.Matches(inspection, known, default));
    }

    [Theory]
    [InlineData("file data")]
    [InlineData("file number")]
    [InlineData("file attributes")]
    [InlineData("different directory")]
    [InlineData("partial")]
    [InlineData("missing child")]
    [InlineData("brand")]
    [InlineData("system")]
    [InlineData("marker")]
    [InlineData("primary padding")]
    [InlineData("supplementary padding")]
    [InlineData("descriptor length")]
    [InlineData("endian")]
    [InlineData("shared root")]
    [InlineData("root self")]
    [InlineData("cycle")]
    [InlineData("other source")]
    public void IncompleteOrContradictoryEvidenceCannotSelectTheRule(string obstacle)
    {
        var (i, known) = Create(132);
        if (obstacle == "file data") known[20].Data[138] = 1;
        if (obstacle == "file number") known[20].Data[154] = 7;
        if (obstacle == "file attributes") known[20].Data[150] = 255;
        if (obstacle == "different directory") known[21].Data[42] = 7;
        if (obstacle == "partial") known[20].Known[138] = false;
        if (obstacle == "missing child") known.Remove(21);
        if (obstacle == "brand") known[16].Data[574] = (byte)'A';
        if (obstacle == "system") known[16].Data[8] = (byte)'X';
        if (obstacle == "marker") known[17].Data[1024] = 0;
        if (obstacle == "primary padding") known[16].Data[190] = 0;
        if (obstacle == "supplementary padding") known[17].Data[190] = 32;
        if (obstacle == "descriptor length") known[17].Data[156] = 34;
        if (obstacle == "endian") known[16].Data[162] = 1;
        if (obstacle == "shared root") Both(known[17].Data.AsSpan(158), 20);
        if (obstacle == "root self") known[20].Data[33] = 1;
        if (obstacle == "cycle") Both(known[20].Data.AsSpan(162), 20);
        if (obstacle == "other source") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        Assert.False(DicLoggedUniformXaLayout.Matches(i, known, default));
    }

    [Fact]
    public void CancellationIsObserved()
    {
        var (i, known) = Create(132);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => DicLoggedUniformXaLayout.Matches(i, known, stop.Token));
    }

    private static (SkeletonInspectionResult, Dictionary<long, (byte[] Data, bool[] Known)>) Create(byte number)
    {
        var known = new Dictionary<long, (byte[], bool[])>();
        byte[] Page(long lba) { var b = new byte[2048]; known[lba] = (b, Enumerable.Repeat(true, 2048).ToArray()); return b; }
        foreach (int lba in new[] { 16, 17 })
        {
            var b = Page(lba); b[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(b.AsSpan(1));
            "CD-RTOS CD-BRIDGE"u8.CopyTo(b.AsSpan(8)); "CD-XA001"u8.CopyTo(b.AsSpan(1024));
            if (lba == 17) "%/E"u8.CopyTo(b.AsSpan(88));
            b[156] = 48; b[188] = 1; if (lba == 16) b.AsSpan(190, 14).Fill(32);
            Both(b.AsSpan(158), (uint)(lba == 16 ? 20 : 30)); Both(b.AsSpan(166), 2048);
        }
        var root = Page(20);
        Record(root.AsSpan(0), 20, 0, true, number); Record(root.AsSpan(48), 20, 1, true, number);
        Record(root.AsSpan(96), 35, (byte)'F', false, number, 16); Record(root.AsSpan(160), 21, (byte)'D', true, number);
        var child = Page(21);
        Record(child.AsSpan(0), 21, 0, true, number); Record(child.AsSpan(48), 20, 1, true, number);
        var i = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352, 2352, 0, 40, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
        return (i, known);
    }
    private static void Record(Span<byte> b, uint lba, byte id, bool directory, byte number, int padding = 0)
    {
        b[0] = (byte)(48 + padding); Both(b[2..], lba); Both(b[10..], 2048); b[25] = (byte)(directory ? 2 : 0); b[32] = 1; b[33] = id;
        b[38 + padding] = directory ? (byte)0x8D : (byte)0x09; b[39 + padding] = directory ? (byte)0x55 : (byte)0x11;
        b[40 + padding] = (byte)'X'; b[41 + padding] = (byte)'A'; b[42 + padding] = number;
    }
    private static void Both(Span<byte> b, uint n)
    { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
}
