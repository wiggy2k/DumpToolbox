namespace DumpToolbox.Core.Tests;

public sealed class DicKnownSystemAreaRecoveryTests
{
    private const string Formatter = "The Personal RomMaker (Windows V2.00)";

    [Fact]
    public void DataLastTrackUsesAbsoluteLbasForProtection()
    {
        var inspection = Inspection(false, "unused") with { BaseLba = 100, DicExactMainInfoLbas = new HashSet<long> { 107 } };
        var original = Enumerable.Range(0, 16).Select(_ => new byte[2048]).ToArray();
        Assert.Null(DicKnownSystemAreaRecoveryService.BuildPatches(inspection, original,
            SkeletonResurrectionService.BuildRepeatedTextSystemArea(Formatter, 5)));
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, 9, false)]
    [InlineData(true, 5, false)]
    [InlineData(true, 15, false)]
    [InlineData(false, 1, true)]
    [InlineData(true, 7, true)]
    public async Task RecoversFormatterAndStartSectorUsingWholeImageHashes(bool raw, int firstSector, bool lineFeed)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string baseline = Path.Combine(root, "rebuilt.bin"), expected = Path.Combine(root, "target.bin");
            byte[] target = BuildImage(raw, Formatter, firstSector, lineFeed);
            File.WriteAllBytes(baseline, BuildImage(raw)); File.WriteAllBytes(expected, target);
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = Inspection(raw, baseline) with
            {
                ExpectedImageCrc32 = hashes.Hashes["CRC32"],
                ExpectedImageMd5 = hashes.Hashes["MD5"],
                ExpectedImageSha1 = hashes.Hashes["SHA-1"]
            };
            var result = await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(inspection, baseline);
            Assert.NotNull(result);
            Assert.Equal(16 - firstSector, result.ChangedSectors);
            Assert.Equal(target, File.ReadAllBytes(baseline));
            Assert.Empty(Directory.GetFiles(root, "*.system-area-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CrcMatchCannotPromoteCandidateWhenStrongHashDiffers()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string baseline = Path.Combine(root, "rebuilt.iso"), expected = Path.Combine(root, "target.iso");
            byte[] original = BuildImage(false);
            File.WriteAllBytes(baseline, original); File.WriteAllBytes(expected, BuildImage(false, Formatter, 7));
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = Inspection(false, baseline) with
            { ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = new string('0', 32) };
            Assert.Null(await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(inspection, baseline));
            Assert.Equal(original, File.ReadAllBytes(baseline));
            Assert.Empty(Directory.GetFiles(root, "*.system-area-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("mainInfo")]
    [InlineData("raw override")]
    [InlineData("exact zero")]
    [InlineData("fill55")]
    [InlineData("file extent")]
    [InlineData("nonzero bytes")]
    public void TemplatesCannotOverwriteAuthoritativeOrOccupiedSectors(string evidence)
    {
        var inspection = Inspection(false, "unused");
        var original = Enumerable.Range(0, 16).Select(_ => new byte[2048]).ToArray();
        inspection = evidence switch
        {
            "mainInfo" => inspection with { DicExactMainInfoLbas = new HashSet<long> { 7 } },
            "raw override" => inspection with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [7] = [] } },
            "exact zero" => inspection with { DicExactZeroSectorLbas = new HashSet<long> { 7 } },
            "fill55" => inspection with { DicFill55ExceptHeaderLbas = new HashSet<long> { 7 } },
            "file extent" => inspection with { Entries = [new("/ordinary.dat", 7, 1, null, null)] },
            _ => inspection
        };
        if (evidence == "nonzero bytes") original[7][100] = 42;
        Assert.Null(DicKnownSystemAreaRecoveryService.BuildPatches(inspection, original,
            SkeletonResurrectionService.BuildRepeatedTextSystemArea(Formatter, 5)));
    }

    private static SkeletonInspectionResult Inspection(bool raw, string path) =>
        new(path, "", raw ? SkeletonImageKind.Raw2352 : SkeletonImageKind.Cooked2048,
            raw ? 2352 : 2048, 0, 16, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);

    private static byte[] BuildImage(bool raw, string? formatter = null, int firstSector = 0, bool lineFeed = false)
    {
        byte[] payload = formatter is null ? new byte[16 * 2048] :
            SkeletonResurrectionService.BuildRepeatedTextSystemArea(formatter, firstSector, lineFeed);
        if (!raw) return payload;
        var image = new byte[16 * 2352];
        for (int lba = 0; lba < 16; lba++)
            SkeletonResurrectionService.BuildMode1Sector(lba, payload.AsSpan(lba * 2048, 2048), image.AsSpan(lba * 2352, 2352));
        return image;
    }
}
