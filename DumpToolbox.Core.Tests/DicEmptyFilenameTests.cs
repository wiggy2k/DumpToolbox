namespace DumpToolbox.Core.Tests;

public sealed class DicEmptyFilenameTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExtractorPreservesEmptyNamesAndFileDirectoryCollisions(bool collision, bool unavailableTrack)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var image = new byte[40 * 2048];
            image[16 * 2048] = 1; "CD001"u8.CopyTo(image.AsSpan(16 * 2048 + 1)); image[16 * 2048 + 6] = 1;
            Both32(image.AsSpan(16 * 2048 + 80, 8), 40);
            image[16 * 2048 + 128] = 0; image[16 * 2048 + 129] = 8; image[16 * 2048 + 130] = 8;
            Record(image.AsSpan(16 * 2048 + 156), 20, 2048, true, [0]);
            image[17 * 2048] = 255; "CD001"u8.CopyTo(image.AsSpan(17 * 2048 + 1)); image[17 * 2048 + 6] = 1;
            int pos = 20 * 2048;
            pos += Record(image.AsSpan(pos), 20, 2048, true, [0]);
            pos += Record(image.AsSpan(pos), 20, 2048, true, [1]);
            pos += Record(image.AsSpan(pos), 21, 2048, true, [(byte)'D']);
            if (collision) pos += Record(image.AsSpan(pos), 30, 1, false, [(byte)'D']);
            if (collision && unavailableTrack) Record(image.AsSpan(pos), 50, 1, false, "OUTSIDE"u8.ToArray());
            pos = 21 * 2048;
            pos += Record(image.AsSpan(pos), 21, 2048, true, [0]);
            pos += Record(image.AsSpan(pos), 20, 2048, true, [1]);
            if (!collision) pos += Record(image.AsSpan(pos), 30, 1, false, [0, 0]);
            if (!collision && unavailableTrack) Record(image.AsSpan(pos), 50, 1, false, "OUTSIDE"u8.ToArray());
            image[30 * 2048] = 69;
            string path = Path.Combine(root, "source.iso"), files = Path.Combine(root, "files");
            File.WriteAllBytes(path, image);
            var result = await new DicDonorImageService().ExtractAllAsync(path, files);
            Assert.Equal(1, result.FilesExtracted);
            string extracted = collision ? Path.Combine(files, DiscExtractionHostNames.EncodeFileCollision("D")) : Path.Combine(files, "D", "_");
            Assert.Equal(new byte[] { 69 }, File.ReadAllBytes(extracted));
            Assert.True(Directory.Exists(Path.Combine(files, "D")));
            if (unavailableTrack)
            {
                Assert.Contains(result.Warnings, warning => warning.Contains("OUTSIDE") && warning.Contains("outside donor image"));
                Assert.Empty(Directory.GetFiles(files, "*.partial", SearchOption.AllDirectories));
                Assert.Empty(Directory.GetFiles(files, "OUTSIDE", SearchOption.AllDirectories));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    static void Both32(Span<byte> bytes, uint value)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value);
    }
    static int Record(Span<byte> bytes, uint extent, uint length, bool directory, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0);
        bytes[..size].Clear(); bytes[0] = (byte)size; Both32(bytes[2..10], extent); Both32(bytes[10..18], length);
        bytes[18] = 120; bytes[19] = 1; bytes[20] = 1; bytes[25] = directory ? (byte)2 : (byte)0;
        bytes[28] = 1; bytes[31] = 1; bytes[32] = (byte)name.Length; name.CopyTo(bytes[33..]); return size;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyFilenameMatchesTheHostPlaceholderUsingLoggedParentAndSize(bool escapedDot)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "D"));
            string leaf = escapedDot ? DiscExtractionHostNames.Encode(".") : "_";
            File.WriteAllBytes(Path.Combine(root, "D", leaf), [69]);
            var entry = new SkeletonContentEntry("/D/", 30, 1, null, null, RequiresSource: true, IsoOriginalPath: "/D/");
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Cooked2048, 2048, 0, 40, [entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection, root, true);
            Assert.Equal("ISO empty filename host placeholder + exact parent path and size", Assert.Single(matches).Value.MatchMethod);
            File.WriteAllBytes(Path.Combine(root, "D", leaf), [69, 70]);
            Assert.Empty(await new SkeletonResurrectionService().MatchSourcesAsync(inspection, root, true));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
