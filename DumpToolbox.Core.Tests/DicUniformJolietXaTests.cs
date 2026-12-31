using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public class DicUniformJolietXaTests
{
    [Theory]
    [InlineData(0, "none", true)]
    [InlineData(1, "none", true)]
    [InlineData(2, "none", true)]
    [InlineData(2, "wrong-md5", false)]
    [InlineData(2, "wrong-sha1", false)]
    [InlineData(2, "capture", false)]
    public async Task RootPrefixLeavesEqualNumberedChildRecordsUnchanged(int mode, string obstacle, bool accepted)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int size = mode == 0 ? 2048 : 2352, user = mode == 0 ? 0 : mode == 1 ? 16 : 24;
            var baseline = Image(mode, 0, false, stableFileNumber: 70);
            var target = (byte[])baseline.Clone();
            int start = 30 * size;
            for (int record = user, count = 0; count < 3; count++, record += target[start + record])
                target[start + record + target[start + record] - 6] = 222;
            if (mode != 0) SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(start, size));
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, baseline);
            var inspection = new SkeletonInspectionResult(path, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                size, 0, 40, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                Crc32.Compute(target).ToString("x8"), Convert.ToHexString(System.Security.Cryptography.MD5.HashData(target)), Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(target)));
            if (obstacle == "wrong-md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
            if (obstacle == "wrong-sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
            if (obstacle == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 30 } };
            var hashes = await new HashCalculationService().CalculateAsync(path, new());
            var result = await new DicUniformJolietXaRecoveryService().TryRecoverRootPrefixAsync(inspection, path, hashes, null, default, []);
            Assert.Equal(accepted, result is not null);
            if (accepted) Assert.Equal(path, result!.FilePath);
            Assert.Equal(accepted ? target : baseline, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task SharedNumberCanBeVerifiedTogetherWithOtherMetadata(int mode, bool rename)
        => await Check(mode, rename, "none", true);

    [Theory]
    [InlineData("wrong strong hash")]
    [InlineData("logged sector")]
    [InlineData("occupied directory")]
    [InlineData("primary directory")]
    public async Task UnprovenOrConflictingCandidatesLeaveImageUntouched(string obstacle)
        => await Check(1, false, obstacle, false);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MixedResiduesCanRecoverAHashVerifiedSharedNumber(int mode)
        => await Check(mode, false, "mixed numbers", true);

    [Fact]
    public async Task MixedResiduesStillRequireEveryStrongHash()
        => await Check(1, false, "wrong strong hash", false, mixed: true);

    [Fact]
    public async Task AlreadyCorrectLoggedXaFieldsAreRetainedWhileOtherFieldsAreRecovered()
        => await Check(1, false, "logged unchanged", true, mixed: true, targetNumber: 0);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SelectedResidueGroupsLeaveIndependentXaValuesUnchanged(int mode)
        => await Check(mode, false, "none", true, mixed: true, targetNumber: 0, stableFileNumber: 70);

    [Theory]
    [InlineData(0, "none", true)]
    [InlineData(1, "none", true)]
    [InlineData(2, "none", true)]
    [InlineData(2, "wrong strong hash", false)]
    public async Task SharedAppPipelineVerifiesXaRecoveryAndRejectsWrongStrongHash(int mode, string obstacle, bool accepted)
        => await Check(mode, false, obstacle, accepted, pipeline: true);

    [Theory]
    [InlineData(0, "none", true)]
    [InlineData(1, "none", true)]
    [InlineData(2, "none", true)]
    [InlineData(1, "wrong strong hash", false)]
    [InlineData(2, "logged sector", false)]
    public async Task ThreeSemanticFieldsInSingleFileTreesAreRecoverable(int mode, string obstacle, bool accepted)
        => await Check(mode, false, obstacle, accepted, singleFile: true);

    [Theory]
    [InlineData("CRC32")]
    [InlineData("SHA-1")]
    public async Task ThreeFieldRepairRequiresEverySuppliedHash(string algorithm)
        => await Check(2, false, "wrong " + algorithm, false, singleFile: true);

    [Theory]
    [InlineData(0, 4, "none", true)]
    [InlineData(1, 4, "none", true)]
    [InlineData(2, 4, "none", true)]
    [InlineData(0, 12, "none", true)]
    [InlineData(1, 12, "none", true)]
    [InlineData(2, 12, "none", true)]
    [InlineData(1, 4, "wrong CRC32", false)]
    [InlineData(1, 4, "wrong strong hash", false)]
    [InlineData(2, 4, "wrong SHA-1", false)]
    [InlineData(1, 4, "logged sector", false)]
    [InlineData(2, 4, "nonzero padding", false)]
    public async Task XaTrailerCanFollowZeroPaddingWithoutTreatingOtherDataAsXa(int mode, int padding, string obstacle, bool accepted)
        => await Check(mode, false, obstacle, accepted, singleFile: true, paddingLength: padding);

    private static async Task Check(int mode, bool rename, string obstacle, bool accepted, bool mixed = false, byte targetNumber = 157, byte? stableFileNumber = null, bool pipeline = false, bool singleFile = false, int paddingLength = 0)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int sectorSize = mode == 0 ? 2048 : 2352;
            byte[] baseline = Image(mode, 0, false, primary: obstacle == "primary directory", stableFileNumber: stableFileNumber, singleFile: singleFile, paddingLength: paddingLength, nonzeroPadding: obstacle == "nonzero padding"),
                target = Image(mode, targetNumber, rename, primary: obstacle == "primary directory", stableFileNumber: stableFileNumber, singleFile: singleFile, paddingLength: paddingLength, nonzeroPadding: obstacle == "nonzero padding");
            if (mixed || obstacle == "mixed numbers") baseline = Image(mode, 0, false, true, stableFileNumber: stableFileNumber);
            string image = Path.Combine(root, "image.bin"), original = Path.Combine(root, "expected.bin");
            File.WriteAllBytes(image, baseline); File.WriteAllBytes(original, target);
            var expected = await new HashCalculationService().CalculateAsync(original, new());
            var baselineHashes = await new HashCalculationService().CalculateAsync(image, new());
            var entries = obstacle == "occupied directory"
                ? new[] { new SkeletonContentEntry("/PAYLOAD.BIN", 30, 2048, null, null) }
                : Array.Empty<SkeletonContentEntry>();
            var inspection = new SkeletonInspectionResult(image, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                sectorSize, 0, 40, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                expected.Hashes["CRC32"], obstacle == "wrong strong hash" ? new string('0', 32) : expected.Hashes["MD5"], expected.Hashes["SHA-1"]);
            if (obstacle is "logged sector" or "logged unchanged") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 30 } };
            if (obstacle == "wrong CRC32") inspection = inspection with { ExpectedImageCrc32 = "00000000" };
            if (obstacle == "wrong SHA-1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
            var patches = new List<ImageBytePatch>();
            if (rename)
            {
                var named = Image(mode, 0, true);
                patches.Add(new(31L * sectorSize, baseline.AsSpan(31 * sectorSize, sectorSize).ToArray(),
                    named.AsSpan(31 * sectorSize, sectorSize).ToArray()));
            }
            bool recovered;
            if (pipeline)
                recovered = await new DicRebuildRecoveryService().TryRecoverAsync(inspection,
                    new(image, 0, 0, baseline.LongLength), new Dictionary<string, SkeletonSourceMatch>(), root,
                    new(false, 0, 0, 0, "ISO9660-only", []), false, baselineHashes) == true;
            else
                recovered = await new DicUniformJolietXaRecoveryService().TryRecoverAsync(inspection, image, baselineHashes,
                    metadataPatches: patches) is not null;
            Assert.Equal(accepted, recovered);
            Assert.Equal(accepted ? target : baseline, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(root, true); }
    }

    private static byte[] Image(int mode, byte number, bool rename, bool mixed = false, bool primary = false, byte? stableFileNumber = null, bool singleFile = false, int paddingLength = 0, bool nonzeroPadding = false)
    {
        var payloads = Enumerable.Range(0, 40).Select(_ => new byte[2048]).ToArray();
        var svd = payloads[17]; svd[0] = 2; "CD001"u8.CopyTo(svd.AsSpan(1)); svd[6] = 1;
        Record(svd, 156, 30, 2048, 2, [0], null);
        if (primary) { payloads[16] = (byte[])svd.Clone(); payloads[16][0] = 1; }
        int p = Record(payloads[30], 0, 30, 2048, 2, [0], number);
        p += Record(payloads[30], p, 30, 2048, 2, [1], number);
        if (singleFile)
        {
            byte[] name = Encoding.BigEndianUnicode.GetBytes(rename ? "Omega;1" : "Alpha;1");
            Record(payloads[30], p, 35, 4, 0, name, number, paddingLength);
            if (paddingLength > 0 && nonzeroPadding) payloads[30][p + 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0)] = 0x55;
        }
        else
        {
            Record(payloads[30], p, 31, 2048, 2, Encoding.BigEndianUnicode.GetBytes("Child"), number);
            p = Record(payloads[31], 0, 31, 2048, 2, [0], mixed ? (byte)9 : number);
            p += Record(payloads[31], p, 30, 2048, 2, [1], number);
            Record(payloads[31], p, 35, 4, 0, Encoding.BigEndianUnicode.GetBytes(rename ? "Omega;1" : "Alpha;1"), stableFileNumber ?? number);
        }
        new byte[] { 1, 2, 3, 4 }.CopyTo(payloads[35], 0);
        int sectorSize = mode == 0 ? 2048 : 2352; var result = new byte[40 * sectorSize];
        for (int lba = 0; lba < 40; lba++)
        {
            var frame = result.AsSpan(lba * sectorSize, sectorSize);
            if (mode == 0) payloads[lba].CopyTo(frame);
            else if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payloads[lba], frame);
            else
            {
                SkeletonResurrectionService.BuildMode1Sector(lba, new byte[2048], frame);
                frame[15] = 2; frame.Slice(16, 8).Clear(); payloads[lba].CopyTo(frame[24..]);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(frame, false);
            }
        }
        return result;
    }

    private static int Record(byte[] data, int offset, uint extent, uint length, byte flags, byte[] id, byte? number, int paddingLength = 0)
    {
        int tail = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0) + paddingLength, size = tail + (number is null ? 0 : 14);
        var record = data.AsSpan(offset, size); record[0] = (byte)size;
        BinaryPrimitives.WriteUInt32LittleEndian(record[2..], extent); BinaryPrimitives.WriteUInt32BigEndian(record[6..], extent);
        BinaryPrimitives.WriteUInt32LittleEndian(record[10..], length); BinaryPrimitives.WriteUInt32BigEndian(record[14..], length);
        record[25] = flags; record[28] = record[31] = 1; record[32] = (byte)id.Length; id.CopyTo(record[33..]);
        if (number is byte value) { record[tail + 6] = (byte)'X'; record[tail + 7] = (byte)'A'; record[tail + 8] = value; }
        return size;
    }
}
