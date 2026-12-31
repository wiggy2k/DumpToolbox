using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicPostVolumeReplayTests
{
    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, true)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, false, true, false, true)]
    public async Task ReplayRequiresStrongHashesAndPreservesExactLoggedZeros(bool raw, bool wrongSha1, bool protectedZero, bool withMetadata, bool tailInsideVolume)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int size = raw ? 2352 : 2048; var baseline = new byte[48 * size];
            if (raw) for (int l = 0; l < 48; l++) SkeletonResurrectionService.BuildMode1Sector(l, new byte[2048], baseline.AsSpan(l * size, size));
            void Set(byte[] image, int lba, byte[] data) { if (raw) SkeletonResurrectionService.BuildMode1Sector(lba, data, image.AsSpan(lba * size, size)); else data.CopyTo(image, lba * size); }
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1));
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80), tailInsideVolume ? 48u : 40u); BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(84), tailInsideVolume ? 48u : 40u); Set(baseline, 16, pvd);
            var data = new byte[2048]; new Random(57).NextBytes(data); Set(baseline, 38, data);
            var expected = (byte[])baseline.Clone(); Set(expected, 44, data);
            IReadOnlyList<ImageBytePatch>? metadata = null;
            if (withMetadata)
            {
                var changed = new byte[2048]; changed[4] = 123; Set(expected, 17, changed);
                metadata = [new(17L * size, baseline.AsSpan(17 * size, size).ToArray(), expected.AsSpan(17 * size, size).ToArray())];
            }
            string path = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin");
            File.WriteAllBytes(path, baseline); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(path, "", raw ? SkeletonImageKind.Raw2352 : SkeletonImageKind.Cooked2048, size, 0, 48,
                [new("/FILE", 38, 2048, null, null)], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], hashes.Hashes["MD5"], wrongSha1 ? new string('0', 40) : hashes.Hashes["SHA-1"])
            { DicExactZeroSectorLbas = protectedZero ? new HashSet<long> { 44 } : null };
            var result = await new DicPostVolumeReplayRecoveryService().TryRecoverAsync(inspection, path, metadataPatches: metadata);
            Assert.Equal(!wrongSha1 && !protectedZero, result is not null);
            Assert.Equal(wrongSha1 || protectedZero ? baseline : expected, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, true); }
    }
}
