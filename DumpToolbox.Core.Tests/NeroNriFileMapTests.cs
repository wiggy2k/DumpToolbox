using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class NeroNriFileMapTests
{
    [Theory]
    [InlineData(54u)]
    [InlineData(56u)]
    [InlineData(261u)]
    public void DualNameProjectUsesTheLongNameAndItsOwnValidatedTrailer(uint owner)
    {
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        writer.Write((byte)14); writer.Write(Encoding.ASCII.GetBytes("NeroISO0.02.05")); writer.Write(new byte[17]);
        foreach (var item in new[] { (Short: "FIRST.BMP", Long: "First long name.bmp", Size: 17u, Extent: 100u), (Short: "SECOND.BMP", Long: "Second long name.bmp", Size: 29u, Extent: 200u) })
        {
            writer.Write((byte)item.Short.Length); writer.Write(Encoding.ASCII.GetBytes(item.Short));
            writer.Write((byte)item.Long.Length); writer.Write(Encoding.ASCII.GetBytes(item.Long));
            writer.Write(32u); writer.Write(item.Size); writer.Write(42u); writer.Write(new byte[24]);
            writer.Write(new byte[] {70,83,73,90,10,0,1,0,0,0,8,0}); writer.Write((ulong)item.Size);
            writer.Write(new byte[] {69,78,68,33,2,0,0,0,0,0}); writer.Write(owner); writer.Write(item.Extent);
        }
        var bytes = stream.ToArray();
        Assert.Empty(NeroNriFileMap.Read(bytes, owner + 1));
        Assert.Equal(new[] { new NeroNriFileReference("First long name.bmp",100,17), new NeroNriFileReference("Second long name.bmp",200,29) }, NeroNriFileMap.Read(bytes));
        int size = bytes.AsSpan().IndexOf("FSIZ"u8); bytes[size + 12] = 18;
        Assert.Equal(new[] { new NeroNriFileReference("Second long name.bmp",200,29) }, NeroNriFileMap.Read(bytes));
    }

    [Fact]
    public void ExtentBelongsToItsRecordTrailerRatherThanTheFollowingName()
    {
        var bytes = Project(("first.bmp", 17u, 100u), ("second.bmp", 29u, 200u));
        var references = NeroNriFileMap.Read(bytes);
        Assert.Equal(new[] { new NeroNriFileReference("first.bmp", 100, 17), new NeroNriFileReference("second.bmp", 200, 29) }, references);
    }

    [Fact]
    public void RejectsUnsupportedProjectVersion()
    {
        var bytes = Project(("file.bmp", 17u, 100u));
        bytes[14] = (byte)'4';
        Assert.Empty(NeroNriFileMap.Read(bytes));
    }

    [Fact]
    public void RejectsDisagreeingSizeEvidence()
    {
        var bytes = Project(("file.bmp", 17u, 100u));
        int size = bytes.AsSpan().IndexOf("FSIZ"u8);
        bytes[size + 12] = 18;
        Assert.Empty(NeroNriFileMap.Read(bytes));
    }

    [Fact]
    public void RejectsTruncatedExtentTrailer()
    {
        var bytes = Project(("file.bmp", 17u, 100u));
        Assert.Empty(NeroNriFileMap.Read(bytes.AsSpan(0, bytes.Length - 2)));
    }

    [Theory]
    [InlineData("../file.bmp")]
    [InlineData("folder\\file.bmp")]
    public void RejectsPathsWhereALeafNameIsRequired(string name)
        => Assert.Empty(NeroNriFileMap.Read(Project((name, 17u, 100u))));

    private static byte[] Project(params (string Name, uint Size, uint Extent)[] records)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)14);
        writer.Write(Encoding.ASCII.GetBytes("NeroISO0.02.03"));
        writer.Write(new byte[17]);
        foreach (var record in records)
        {
            writer.Write((byte)0);
            writer.Write((byte)record.Name.Length);
            writer.Write(Encoding.ASCII.GetBytes(record.Name));
            writer.Write(32u);
            writer.Write(record.Size);
            writer.Write(42u);
            writer.Write(new byte[] { 70, 83, 73, 90, 10, 0, 1, 0, 0, 0, 8, 0 });
            writer.Write((ulong)record.Size);
            writer.Write(new byte[] { 69, 78, 68, 33, 2, 0, 0, 0, 0, 0 });
            writer.Write(0x105u);
            writer.Write(record.Extent);
        }
        return stream.ToArray();
    }
}
