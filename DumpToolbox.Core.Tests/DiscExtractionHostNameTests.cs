namespace DumpToolbox.Core.Tests;

public sealed class DiscExtractionHostNameTests
{
    [Theory]
    [InlineData("XSERVER.")]
    [InlineData("AUX.txt")]
    [InlineData("name:part.txt")]
    [InlineData("trailing ")]
    [InlineData("RESOURCES")]
    public async Task EscapedHostNamesMatchUsingTheirOriginalDiscPath(string name)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string escaped = name == "RESOURCES" ? DiscExtractionHostNames.EncodeFileCollision(name) : DiscExtractionHostNames.Encode(name);
            Assert.NotEqual(name, escaped); Assert.Equal(name, DiscExtractionHostNames.Decode(escaped));
            File.WriteAllBytes(Path.Combine(root, escaped), [1,2,3]);
            var entry = new SkeletonContentEntry("/" + name, 30, 3, null, null, RequiresSource:true, IsoOriginalPath:"/" + name);
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Cooked2048, 2048, 0, 40, [entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator);
            var match = Assert.Single(await new SkeletonResurrectionService().MatchSourcesAsync(inspection, root, true));
            Assert.Equal(Path.Combine(root, escaped), match.Value.SourcePath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void AnOrdinaryMarkerLikeFilenameIsNotDecodedAsAnOrdinaryDiscName()
    {
        const string name = "__DIC_HOST_666F6F";
        Assert.Equal(name, DiscExtractionHostNames.Decode(name));
        Assert.Equal("ordinary.txt", DiscExtractionHostNames.Encode("ordinary.txt"));
    }
}
