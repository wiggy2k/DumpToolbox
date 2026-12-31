using System.Text;
using Xunit;

namespace DumpToolbox.Core.Tests;

public sealed class DicFilenameEncodingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VolumeDescriptionPreservesLegacyAndUtf8Names(bool utf8)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, (utf8 ? Encoding.UTF8 : Encoding.Latin1).GetBytes("FullPath: /JÜRGEN~1.HTM\r\n"));
            Assert.Equal("FullPath: /JÜRGEN~1.HTM", DicLogImportService.ReadVolumeDescriptionLines(path).Single());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PrimaryIdentifierPreservesHighBytesWithoutWildcardReplacement()
    {
        Assert.Equal("JÜRGEN~1.HTM;1", DicDonorImageService.DecodeIdentifier(Encoding.Latin1.GetBytes("JÜRGEN~1.HTM;1"), false));
        Assert.NotEqual("J?RGEN~1.HTM;1", DicDonorImageService.DecodeIdentifier(Encoding.Latin1.GetBytes("JÜRGEN~1.HTM;1"), false));
        Assert.Equal("Jürgen", DicDonorImageService.DecodeIdentifier(Encoding.BigEndianUnicode.GetBytes("Jürgen"), true));
    }
}
