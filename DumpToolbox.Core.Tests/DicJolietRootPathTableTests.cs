using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public class DicJolietRootPathTableTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task RootEncodingAndOtherMetadataAreVerifiedAcrossDeclaredCopies(int mode, bool alias)
        => await Check(mode, alias, "none", true);

    [Theory]
    [InlineData("wrong strong hash")]
    [InlineData("logged table")]
    [InlineData("occupied table")]
    [InlineData("nonzero identifier")]
    public async Task ConflictingEvidencePreventsPromotion(string obstacle)
        => await Check(1, false, obstacle, false);

    private static async Task Check(int mode, bool alias, string obstacle, bool accept)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int sectorSize = mode == 0 ? 2048 : 2352;
            byte[] before = Image(mode, 1, false, alias, obstacle == "nonzero identifier"),
                named = Image(mode, 1, true, alias, obstacle == "nonzero identifier"),
                target = Image(mode, 2, true, alias, obstacle == "nonzero identifier");
            string image = Path.Combine(root, "image.bin"), original = Path.Combine(root, "expected.bin");
            File.WriteAllBytes(image, before); File.WriteAllBytes(original, target);
            var expected = await new HashCalculationService().CalculateAsync(original, new());
            var hashes = await new HashCalculationService().CalculateAsync(image, new());
            var entries = obstacle == "occupied table" ? new[] { new SkeletonContentEntry("/FILE.BIN", 30, 1, null, null) } : [];
            var inspection = new SkeletonInspectionResult(image, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                sectorSize, 0, 40, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                expected.Hashes["CRC32"], obstacle == "wrong strong hash" ? new string('0', 32) : expected.Hashes["MD5"], expected.Hashes["SHA-1"]);
            if (obstacle == "logged table") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 30 } };
            ImageBytePatch[] patches = [new(35L * sectorSize, before.AsSpan(35 * sectorSize, sectorSize).ToArray(),
                named.AsSpan(35 * sectorSize, sectorSize).ToArray())];
            var result = await new DicJolietRootPathTableRecoveryService().TryRecoverAsync(inspection, image, hashes, metadataPatches: patches);
            Assert.Equal(accept, result is not null);
            Assert.Equal(accept ? target : before, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(root, true); }
    }

    private static byte[] Image(int mode, byte rootLength, bool otherMetadata, bool alias, bool nonzero)
    {
        var payloads = Enumerable.Range(0, 40).Select(_ => new byte[2048]).ToArray();
        var svd = payloads[17]; svd[0] = 2; "CD001"u8.CopyTo(svd.AsSpan(1)); svd[6] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(132), 10); BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(136), 10);
        BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(140), 30); BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(144), alias ? 30u : 31u);
        BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(148), 32); BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(152), 33);
        svd[156] = 34; svd[181] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(158), 34); BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(162), 34);
        foreach (int lba in alias ? new[] { 30, 32, 33 } : new[] { 30, 31, 32, 33 })
        {
            var table = payloads[lba]; table[0] = rootLength; table[8] = nonzero ? (byte)9 : (byte)0;
            if (lba < 32) { BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(2), 34); table[6] = 1; }
            else { BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(2), 34); table[7] = 1; }
        }
        if (otherMetadata) payloads[35][17] = 77;
        int size = mode == 0 ? 2048 : 2352; var result = new byte[40 * size];
        for (int lba = 0; lba < 40; lba++)
        {
            var frame = result.AsSpan(lba * size, size);
            if (mode == 0) payloads[lba].CopyTo(frame);
            else
            {
                SkeletonResurrectionService.BuildMode1Sector(lba, mode == 1 ? payloads[lba] : new byte[2048], frame);
                if (mode == 2) { frame[15] = 2; frame.Slice(16, 8).Clear(); payloads[lba].CopyTo(frame[24..]); SkeletonResurrectionService.RebuildForm1ProtectionFields(frame, false); }
            }
        }
        return result;
    }
}
