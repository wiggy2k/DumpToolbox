using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicNeroCombinedMetadataTests
{
    [Theory]
    [InlineData(2048, 0x12345678u)]
    [InlineData(2352, 0x12345678u)]
    [InlineData(2352, 0xF369676Bu)]
    public void PrivateBytesAreSolvedTogetherWithMetadataButCrcAloneDoesNotProveTheCandidate(int size, uint privateValue)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        try
        {
            var original = new byte[40 * size];
            if (size == 2352)
                for (int lba = 0; lba < 40; lba++)
                {
                    original[lba * size + 15] = 1;
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(original.AsSpan(lba * size, size));
                }
            File.WriteAllBytes(path, original);
            var info = new NeroSystemAreaRecoveryInfo("!!MS1234.NRI", 30, 3000, "NeroISO0.02.03", "") { DetectedFromDic = true };
            var target = (byte[])original.Clone();
            byte[] system = SkeletonResurrectionService.BuildNeroSystemAreaForPrivateValue(info, privateValue);
            for (int lba = 0; lba < 16; lba++)
            {
                system.AsSpan(lba * 2048, 2048).CopyTo(target.AsSpan(lba * size + (size == 2048 ? 0 : 16), 2048));
                if (size == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(lba * size, size));
            }
            target[20 * size + (size == 2048 ? 0 : 16) + 100] = 7;
            if (size == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(20 * size, size));
            var metadata = new ImageBytePatch(20L * size, original.AsSpan(20 * size, size).ToArray(), target.AsSpan(20 * size, size).ToArray());
            var inspection = new SkeletonInspectionResult(path, "", size == 2048 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                size, 0, 40, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                Crc32.Compute(target).ToString("x8"), Convert.ToHexString(MD5.HashData(target)), Convert.ToHexString(SHA1.HashData(target)))
                { NeroSystemAreaRecovery = info };
            var screen = new ImageCrc32Patches(original.Length, Crc32.Compute(original));
            var alternatives = SkeletonResurrectionService.PreviewDicNeroSystemAreaPatches(inspection, path, [metadata], screen);
            var patch = Assert.Single(alternatives, p => p.Replacement.AsSpan().SequenceEqual(target.AsSpan(0, 16 * size)));
            if (size == 2352) Assert.True(alternatives.Count > 1);
            Assert.Equal(target.AsSpan(0, 16 * size).ToArray(), patch.Replacement);
            Assert.True(DicCombinedMetadata.TryCombine([metadata], [patch], out var combined));
            Assert.Equal(Crc32.Compute(target), screen.Calculate(combined));
            Assert.Equal(original, File.ReadAllBytes(path)); // Preview never mutates the image.

            var wrong = (byte[])metadata.Replacement.Clone(); wrong[size == 2048 ? 100 : 116] = 8;
            if (size == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(wrong);
            var wrongMetadata = metadata with { Replacement = wrong };
            var wrongPatch = SkeletonResurrectionService.PreviewDicNeroSystemAreaPatches(inspection, path, [wrongMetadata], screen).First();
            Assert.Equal(Crc32.Compute(target), screen.Calculate([wrongMetadata, wrongPatch]));
            var wrongImage = (byte[])original.Clone(); wrongPatch.Replacement.CopyTo(wrongImage, 0); wrong.CopyTo(wrongImage, 20 * size);
            Assert.NotEqual(inspection.ExpectedImageSha1, Convert.ToHexString(SHA1.HashData(wrongImage)));
        }
        finally { File.Delete(path); }
    }
}
