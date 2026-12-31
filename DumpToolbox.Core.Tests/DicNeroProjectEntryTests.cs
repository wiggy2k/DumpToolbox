using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicNeroProjectEntryTests
{
    private static readonly NeroNriPayloadRequirement Project = new("!!MS9F86.NRI", 30, 3000, "directory record");

    [Fact]
    public void DistinctHiddenProjectsAreListedEvenWhenSystemAreaRecipeIsAmbiguous()
    {
        string path = Path.Combine(Path.GetTempPath(), "DumpToolbox_NriLog_" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            byte[] first = Convert.FromHexString(
                "52001300000000000013000800000000080000000000000004020000010000010101" +
                "3000FDB603000003B6FD090500000000050967050F0A101904010000010000010E" +
                "21214D53394638362E4E52493B3100");
            byte[] second = (byte[])first.Clone();
            "!!MS1234.NRI;1"u8.CopyTo(second.AsSpan(67));
            var log = new System.Text.StringBuilder();
            foreach (var (lba, record) in new[] { (19, first), (20, first), (21, second) })
            {
                log.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel ==========");
                for (int offset = 0; offset < record.Length; offset += 16)
                    log.AppendLine($"{offset:X4} : {string.Join(" ", record.Skip(offset).Take(16).Select(value => value.ToString("X2")))}");
            }
            File.WriteAllText(path, log.ToString());
            var sectors = new Dictionary<long, byte[]>();
            Assert.Equal(2, DicLogImportService.DetectNeroProjectsFromMainInfoLog(path, sectors).Count);
            Assert.Null(DicLogImportService.DetectNeroProjectFromMainInfoLog(path, sectors));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void HiddenProjectIsRequiredUntilEveryPayloadSectorIsPreserved()
    {
        SkeletonContentEntry missing = Assert.Single(DicLogImportService.AddRequiredNeroProjectEntries(
            Array.Empty<SkeletonContentEntry>(), new[] { Project }, new HashSet<long> { 30 }, 40));
        Assert.Equal(SkeletonSpecialKind.NeroProject, missing.SpecialKind);
        Assert.True(missing.RequiresSource);
        Assert.True(missing.CanRestore);
        Assert.Equal(2, missing.PhysicalSectorCount);

        SkeletonContentEntry preserved = Assert.Single(DicLogImportService.AddRequiredNeroProjectEntries(
            Array.Empty<SkeletonContentEntry>(), new[] { Project }, new HashSet<long> { 30, 31 }, 40));
        Assert.False(preserved.RequiresSource);
    }

    [Fact]
    public void ExistingProjectRecordBecomesSpecialWithoutBeingDuplicated()
    {
        var ordinary = new SkeletonContentEntry("/!!MS9F86.NRI", 30, 3000, null, null);
        SkeletonContentEntry entry = Assert.Single(DicLogImportService.AddRequiredNeroProjectEntries(
            new[] { ordinary }, new[] { Project }, new HashSet<long>(), 40));
        Assert.Equal(SkeletonSpecialKind.NeroProject, entry.SpecialKind);
        Assert.True(entry.RequiresSource);
        Assert.False(Assert.Single(DicLogImportService.AddRequiredNeroProjectEntries(
            Array.Empty<SkeletonContentEntry>(), new[] { Project }, new HashSet<long>(), 31)).CanRestore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredProjectMatchesFromFolderAndRestoresAtItsLoggedExtent(bool privateExtraction)
    {
        string root = Path.Combine(Path.GetTempPath(), "DumpToolbox_DicNri_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            byte[] payload = new byte[3000];
            payload[0] = 13;
            "NeroISO0.02.03"u8.CopyTo(payload.AsSpan(1));
            payload[^1] = 0x42;
            string sourceFolder = privateExtraction
                ? Path.Combine(root, IsoExtractionManifestService.PrivateDirectoryName, "nero") : root;
            Directory.CreateDirectory(sourceFolder);
            File.WriteAllBytes(Path.Combine(sourceFolder, privateExtraction ? "LBA_99999999_" + Project.FileName : Project.FileName), payload);
            string skeleton = Path.Combine(root, "skeleton.bin");
            File.WriteAllBytes(skeleton, BuildImage());
            IReadOnlyList<SkeletonContentEntry> entries = DicLogImportService.AddRequiredNeroProjectEntries(
                Array.Empty<SkeletonContentEntry>(), new[] { Project }, new HashSet<long>(), 40);
            var inspection = new SkeletonInspectionResult(skeleton, string.Empty,
                SkeletonImageKind.Raw2352, 2352, 0, 40, entries, "TEST", 0, 0,
                SourceKind: SkeletonSourceKind.DiscImageCreator);
            var service = new SkeletonResurrectionService();
            string output = Path.Combine(root, "rebuilt.bin");
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResurrectAsync(
                inspection, new Dictionary<string, SkeletonSourceMatch>(), output, false));
            IReadOnlyDictionary<string, SkeletonSourceMatch> matches = await service.MatchSourcesAsync(inspection, root, true);
            Assert.Single(matches);
            await service.ResurrectAsync(inspection, matches, output, false);
            byte[] rebuilt = File.ReadAllBytes(output);
            Assert.Equal(payload[..2048], rebuilt.AsSpan(30 * 2352 + 16, 2048).ToArray());
            Assert.Equal(payload[2048..], rebuilt.AsSpan(31 * 2352 + 16, 952).ToArray());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static byte[] BuildImage()
    {
        byte[] image = new byte[40 * 2352];
        for (int lba = 0; lba < 40; lba++)
        {
            Span<byte> sector = image.AsSpan(lba * 2352, 2352);
            CdRawSectorCodec.InitializeSector(sector, lba, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(2064, 4), CdRawSectorCodec.ComputeEdc(sector[..2064]));
            CdRawSectorCodec.GenerateEcc(sector, false);
        }
        return image;
    }
}
