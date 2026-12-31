using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicToastHfsRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoggedAlternateRecoveryRequiresEveryOriginalHash(bool wrongStrongHash)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string baseline = Path.Combine(root, "rebuilt.iso"), expected = Path.Combine(root, "target.iso"), log = Path.Combine(root, "test_mainInfo.txt");
            var image = new byte[256 * 2048]; Mdb().CopyTo(image, 69 * 2048 + 1024);
            var target = (byte[])image.Clone(); Mdb().CopyTo(target, 20 * 2048 + 1024);
            File.WriteAllBytes(baseline, image); File.WriteAllBytes(expected, target);
            var text = new System.Text.StringBuilder("========== Check Volume Descriptor ==========\n");
            text.AppendLine("========== LBA[000069, 0x00045]: Main Channel ==========");
            for (int offset = 0; offset < 2048; offset += 16)
                text.AppendLine($"{offset:X4} : " + string.Join(" ", image.AsSpan(69 * 2048 + offset, 16).ToArray().Select(b => b.ToString("X2"))));
            File.WriteAllText(log, text.ToString());
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = new SkeletonInspectionResult(baseline, "", SkeletonImageKind.Cooked2048, 2048,
                0, 256, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator) with
            {
                CompanionPaths = [log], ExpectedImageCrc32 = hashes.Hashes["CRC32"],
                ExpectedImageMd5 = wrongStrongHash ? new string('0', 32) : hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"],
                DicHfsPartitions = [new("Toast 9.0.5 HFS Optimizer", "Apple_HFS", 80, 200, 20, 0, 20, 1024, 20, 1536, false, null)]
            };
            var recovery = await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(inspection, baseline);
            Assert.Equal(!wrongStrongHash, recovery is not null);
            Assert.Equal(wrongStrongHash ? image : target, File.ReadAllBytes(baseline));
            Assert.Empty(Directory.GetFiles(root, "*.system-area-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void AlternateMdbRequiresCompleteLoggedEvidenceAndCannotOverwriteExactPrimary(
        bool partial, bool protectedPrimary, bool expected)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[256 * 2048]);
            var partition = new DicHfsPartitionInspection("Toast 9.0.5 HFS Optimizer", "Apple_HFS", 80, 200,
                20, 0, 20, 1024, 20, 1536, false, null);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Cooked2048, 2048,
                0, 256, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator) with
            { DicHfsPartitions = [partition], DicExactMainInfoLbas = protectedPrimary ? new HashSet<long> { 20 } : null };
            var mdb = Mdb();
            byte[] alternate = new byte[2048]; mdb.CopyTo(alternate, 1024);
            var known = Enumerable.Repeat(true, 2048).ToArray(); if (partial) known[1100] = false;
            var evidence = new Dictionary<long, (byte[], bool[])> { [69] = (alternate, known) };
            var candidates = DicToastHfsRecovery.Preview(inspection, path, default, evidence);
            var candidate = candidates.FirstOrDefault(c => c.Pattern == "Toast alternate MDB");
            Assert.Equal(expected, candidate.Patches is not null);
            if (expected)
            {
                var patch = Assert.Single(candidate.Patches!);
                Assert.Equal(20 * 2048, patch.Offset);
                Assert.Equal(mdb, patch.Replacement.Skip(1024).Take(512));
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void InvalidAllocationGeometryRejectsAlternate()
    {
        var mdb = Mdb(); Assert.True(DicToastHfsRecovery.ValidMdb(mdb, 200));
        Assert.False(DicToastHfsRecovery.ValidMdb(mdb, 50));
        BinaryPrimitives.WriteUInt32BigEndian(mdb.AsSpan(20), 513);
        Assert.False(DicToastHfsRecovery.ValidMdb(mdb, 200));
    }

    [Fact]
    public void SharedToastTemplatesRetainOldAndNewMasteringVariants()
    {
        var assessment = new ToastHybridRecoveryAssessment("", "", 20, 0, 200,
            0, 0, 0, 0, 0, 0, 0, 0, 0, false, 0, 0, false, "");
        var templates = SkeletonResurrectionService.EnumerateToastHybridSystemAreas(assessment, 0).ToArray();
        Assert.Contains(templates, t => t.Pattern.Contains("TOAST 2.5 Partition"));
        Assert.Contains(templates, t => t.Pattern.Contains("Toast 9.0.5 HFS Optimizer"));
        Assert.All(templates, t => Assert.Equal(16 * 2048, t.Payload.Length));
    }

    private static byte[] Mdb()
    {
        var mdb = new byte[512];
        BinaryPrimitives.WriteUInt16BigEndian(mdb, 0x4244);
        BinaryPrimitives.WriteUInt16BigEndian(mdb.AsSpan(18), 100);
        BinaryPrimitives.WriteUInt32BigEndian(mdb.AsSpan(20), 512);
        BinaryPrimitives.WriteUInt16BigEndian(mdb.AsSpan(28), 18);
        mdb[36] = 4; "Test"u8.CopyTo(mdb.AsSpan(37));
        return mdb;
    }
}
