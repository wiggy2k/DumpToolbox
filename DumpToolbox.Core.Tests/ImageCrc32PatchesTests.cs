namespace DumpToolbox.Core.Tests;

public sealed class ImageCrc32PatchesTests
{
    [Theory]
    [InlineData(2048)]
    [InlineData(2352)]
    public async Task PrefixInferenceIncludesSuffixChangesAndRejectsWrongMetadata(int sectorSize)
    {
        var original = new byte[sectorSize * 50]; new Random(74).NextBytes(original);
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, original);
            var screen = new ImageCrc32Patches(original.Length, Crc32.Compute(original));
            var metadata = new ImageBytePatch(sectorSize * 30, original.AsSpan(sectorSize * 30, sectorSize).ToArray(), new byte[sectorSize]);
            var suffix = new ImageBytePatch(sectorSize * 49, original.AsSpan(sectorSize * 49, sectorSize).ToArray(), new byte[sectorSize]);
            var expected = (byte[])original.Clone();
            metadata.Replacement.CopyTo(expected, (int)metadata.Offset);
            suffix.Replacement.CopyTo(expected, (int)suffix.Offset);
            uint crc = Crc32.Compute(expected);
            Assert.True(await screen.MatchesPrefixAsync(path, crc, [metadata], [metadata, suffix]));
            Assert.False(await screen.MatchesPrefixAsync(path, crc, [metadata], [metadata]));
            var wrong = metadata with { Replacement = (byte[])metadata.Replacement.Clone() };
            wrong.Replacement[0] = 1;
            Assert.False(await screen.MatchesPrefixAsync(path, crc, [wrong], [wrong, suffix]));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }
    [Theory]
    [InlineData(2048)]
    [InlineData(2352)]
    public void CachedIndependentCrcDeltasEqualWholeImageHash(int sectorSize)
    {
        var random = new Random(91);
        var original = new byte[sectorSize * 40]; random.NextBytes(original);
        uint baseline = Crc32.Compute(original);
        var screen = new ImageCrc32Patches(original.Length, baseline);
        var choices = new List<ImageBytePatch>();
        foreach (int sector in new[] { 0, 18, 39 })
        {
            var replacement = new byte[sectorSize]; random.NextBytes(replacement);
            int offset = sector * sectorSize;
            choices.Add(new(offset, original.AsSpan(offset, sectorSize).ToArray(), replacement));
        }
        uint footerDelta = baseline ^ screen.Calculate([choices[1]]);
        uint formatterDelta = baseline ^ screen.Calculate([choices[0]]);
        uint prediction = screen.Calculate([choices[2]]) ^ footerDelta ^ formatterDelta;
        var materialized = (byte[])original.Clone();
        foreach (var patch in choices) patch.Replacement.CopyTo(materialized, (int)patch.Offset);
        Assert.Equal(Crc32.Compute(materialized), prediction);
        Assert.Equal(screen.Calculate(choices), prediction);
    }

    [Theory]
    [InlineData(2048)]
    [InlineData(2352)]
    public void PredictedCrcEqualsFullHashForDisjointReplacementsAtEveryPosition(int sectorSize)
    {
        var random = new Random(47);
        var original = new byte[sectorSize * 19];
        random.NextBytes(original);
        var calculator = new ImageCrc32Patches(original.Length, Crc32.Compute(original));
        for (int round = 0; round < 20; round++)
        {
            var image = (byte[])original.Clone();
            var patches = new List<ImageBytePatch>();
            foreach (int sector in new[] { 0, 3, 11, 18 })
            {
                var replacement = new byte[sectorSize]; random.NextBytes(replacement);
                int offset = sector * sectorSize;
                patches.Add(new ImageBytePatch(offset, original.AsSpan(offset, sectorSize).ToArray(), replacement));
                replacement.CopyTo(image, offset);
            }
            patches.Reverse();
            Assert.Equal(Crc32.Compute(image), calculator.Calculate(patches));
            Assert.Equal(Crc32.Compute(original), calculator.Calculate([]));
        }
    }

    [Fact]
    public void RejectsOverlapLengthChangesAndOutOfBoundsPatches()
    {
        var calculator = new ImageCrc32Patches(10, 0);
        Assert.Throws<ArgumentException>(() => calculator.Calculate([new(1, [0, 0], [1, 1]), new(2, [0], [1])]));
        Assert.Throws<ArgumentException>(() => calculator.Calculate([new(0, [0], [1, 1])]));
        Assert.Throws<ArgumentException>(() => calculator.Calculate([new(-1, [0], [1])]));
        Assert.Throws<ArgumentException>(() => calculator.Calculate([new(10, [0], [1])]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaterializationPreservesBaselineAndRejectsChangedOriginalBytes(bool changeOriginal)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string source = Path.Combine(root, "source.bin"), candidate = Path.Combine(root, "candidate.bin");
            byte[] baseline = [1, 2, 3, 4, 5];
            await File.WriteAllBytesAsync(source, baseline);
            var preview = new DicJolietMetadataPreview(new(true, 0, 0, 0, "test", []),
                [new(1, changeOriginal ? [9, 9] : [2, 3], [8, 7])]);
            var service = new DicLogImportService();
            if (changeOriginal)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.MaterializeJolietPreviewAsync(source, candidate, preview));
                Assert.False(File.Exists(candidate));
            }
            else
            {
                await service.MaterializeJolietPreviewAsync(source, candidate, preview);
                Assert.Equal(new byte[] { 1, 8, 7, 4, 5 }, await File.ReadAllBytesAsync(candidate));
            }
            Assert.Equal(baseline, await File.ReadAllBytesAsync(source));
        }
        finally { Directory.Delete(root, true); }
    }
}
