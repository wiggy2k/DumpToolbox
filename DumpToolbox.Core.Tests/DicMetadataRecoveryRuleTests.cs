using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicMetadataRecoveryRuleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootXaNumberCombinesWithIndependentLoggedRawModeBits(bool wrongStrongHash)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var cooked = Image(); Both(cooked.AsSpan(16 * 2048 + 158), 19);
            Record(cooked.AsSpan(20 * 2048), 0, 0xFE); Record(cooked.AsSpan(20 * 2048 + 48), 1, 0xFE);
            var baseline = new byte[40 * 2352];
            for (int lba = 0; lba < 40; lba++)
                SkeletonResurrectionService.BuildMode2Form1Sector(lba, cooked.AsSpan(lba * 2048, 2048), 0, 0, 8, 0, baseline.AsSpan(lba * 2352, 2352));
            var target = (byte[])baseline.Clone(); target[20 * 2352 + 24 + 42] = 0; target[20 * 2352 + 24 + 90] = 0;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(20 * 2352, 2352));
            target[38 * 2352 + 15] = 0xE2; target[39 * 2352 + 15] = 0xC2;
            string image = Path.Combine(root, "rebuilt.bin"), expected = Path.Combine(root, "expected.bin");
            File.WriteAllBytes(image, baseline); File.WriteAllBytes(expected, target);
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 40, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                DicBlockIndicatorLbas = new HashSet<long> { 38, 39 },
                DicRawHeaderOverrides = new Dictionary<long, byte[]> { { 38, [0, 2, 0x38] }, { 39, [0, 2, 0x39] } },
                ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = hashes.Hashes["MD5"],
                ExpectedImageSha1 = wrongStrongHash ? new string('0', 40) : hashes.Hashes["SHA-1"]
            };
            var result = await new DicRootXaRecoveryService().TryRecoverAsync(inspection, image);
            Assert.Equal(!wrongStrongHash, result is not null);
            Assert.Equal(wrongStrongHash ? baseline : target, File.ReadAllBytes(image));
            Assert.Empty(Directory.GetFiles(root, "*.raw-error-candidate"));
            Assert.Empty(Directory.GetFiles(root, "*.root-xa-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootXaNumberRequiresEveryOriginalHash(bool wrongStrongHash)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = Image(); Both(image.AsSpan(16 * 2048 + 158), 19);
            Record(image.AsSpan(20 * 2048), 0, 0xCC); Record(image.AsSpan(20 * 2048 + 48), 1, 0xCC);
            string baseline = Path.Combine(root, "rebuilt.iso"), expected = Path.Combine(root, "expected.iso");
            File.WriteAllBytes(baseline, image); var target = (byte[])image.Clone(); target[20 * 2048 + 42] = 0x37; target[20 * 2048 + 90] = 0x37; File.WriteAllBytes(expected, target);
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = Inspection(baseline, hashes) with { ExpectedImageMd5 = wrongStrongHash ? new string('0', 32) : hashes.Hashes["MD5"] };
            var recovered = await new DicRootXaRecoveryService().TryRecoverAsync(inspection, baseline);
            Assert.Equal(!wrongStrongHash, recovered is not null);
            Assert.Equal(wrongStrongHash ? image : target, File.ReadAllBytes(baseline));
            Assert.Empty(Directory.GetFiles(root, "*.root-xa-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoggedFillProtectsFilesFilesystemAndPostVolumeTrackTail(bool wrongStrongHash)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = Image(); Record(image.AsSpan(20 * 2048), 0, null); Record(image.AsSpan(20 * 2048 + 34), 1, null);
            foreach (int lba in new[] { 22, 23, 24 }) DicNumberedFillRecoveryService.Payload(lba).CopyTo(image, lba * 2048);
            image[31 * 2048] = 7; image[31 * 2048 + 1] = 8; image[31 * 2048 + 2] = 9;
            var target = (byte[])image.Clone();
            for (int lba = 0; lba < 32; lba++) if (lba is not (16 or 17 or 20 or 30 or 31)) DicNumberedFillRecoveryService.Payload(lba).CopyTo(target, lba * 2048);
            string baseline = Path.Combine(root, "rebuilt.iso"), expected = Path.Combine(root, "target.iso"), log = Path.Combine(root, "test_mainInfo.txt");
            File.WriteAllBytes(baseline, image); File.WriteAllBytes(expected, target);
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int lba in new[] { 22, 23, 24 })
            {
                text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:X5}]: Main Channel ==========");
                for (int offset = 0; offset < 2048; offset += 16) text.AppendLine($"{offset:X4} : " + string.Join(" ", target.AsSpan(lba * 2048 + offset, 16).ToArray().Select(b => b.ToString("X2"))));
            }
            File.WriteAllText(log, text.ToString());
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = Inspection(baseline, hashes) with
            {
                CompanionPaths = [log], ExpectedImageMd5 = wrongStrongHash ? new string('0', 32) : hashes.Hashes["MD5"],
                Entries = [new("/zero.dat", 30, 2048, null, null), new("/last.dat", 31, 3, null, null)]
            };
            var recovered = await new DicNumberedFillRecoveryService().TryRecoverAsync(inspection, baseline);
            Assert.Equal(!wrongStrongHash, recovered is not null);
            Assert.Equal(wrongStrongHash ? image : target, File.ReadAllBytes(baseline));
            Assert.Empty(Directory.GetFiles(root, "*.numbered-fill-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static SkeletonInspectionResult Inspection(string path, HashCalculationResult hashes) => new(path, "", SkeletonImageKind.Cooked2048,
        2048, 0, 40, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator, hashes.Hashes["CRC32"], hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
    private static byte[] Image()
    {
        var image = new byte[40 * 2048]; var pvd = image.AsSpan(16 * 2048, 2048);
        pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1; Both(pvd[80..], 32); Both(pvd[158..], 20); Both(pvd[166..], 2048);
        var svd = image.AsSpan(17 * 2048, 2048); svd[0] = 2; "CD001"u8.CopyTo(svd[1..]); svd[6] = 1; Both(svd[158..], 20); Both(svd[166..], 2048); "%/@"u8.CopyTo(svd[88..]);
        return image;
    }
    private static void Both(Span<byte> bytes, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    private static void Record(Span<byte> bytes, byte id, byte? xa)
    {
        bytes[0] = (byte)(xa is null ? 34 : 48); Both(bytes[2..], 20); Both(bytes[10..], 2048); bytes[25] = 2; bytes[32] = 1; bytes[33] = id;
        if (xa is byte number) { bytes[40] = (byte)'X'; bytes[41] = (byte)'A'; bytes[42] = number; }
    }
}
