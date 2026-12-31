using System.Buffers.Binary;
namespace DumpToolbox.Core.Tests;

public sealed class DicParentIdentifierRecoveryTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task DuplicateParentIdentifiersCombineWithFormatterOnlyWhenHashesAndEvidenceAllow(bool formatter, bool wrongHash, bool captured)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var original = BuildImage();
            var target = (byte[])original.Clone(); target[25 * 2048 + 67] = 0;
            if (formatter) SkeletonResurrectionService.BuildRepeatedTextSystemArea("The Personal RomMaker (32-bit Windows 95 V4.10)", 1).CopyTo(target, 0);
            string baseline = Path.Combine(root, "rebuilt.iso"), expected = Path.Combine(root, "target.iso");
            File.WriteAllBytes(baseline, original); File.WriteAllBytes(expected, target);
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = new SkeletonInspectionResult(baseline, "", SkeletonImageKind.Cooked2048, 2048, 0, 32, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = wrongHash ? new string('0', 32) : hashes.Hashes["MD5"],
                ExpectedImageSha1 = hashes.Hashes["SHA-1"], DicExactMainInfoLbas = captured ? new HashSet<long> { 25 } : null
            };
            var result = await new DicJolietDirectoryVisibilityRecoveryService().TryRecoverParentIdentifiersAsync(inspection, baseline);
            Assert.Equal(!wrongHash && !captured, result is not null);
            Assert.Equal(wrongHash || captured ? original : target, File.ReadAllBytes(baseline));
            Assert.Empty(Directory.GetFiles(root, "*.directory-visibility-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static byte[] BuildImage()
    {
        var original = new byte[32 * 2048];
            var svd = original.AsSpan(16 * 2048, 2048); svd[0] = 2; "CD001"u8.CopyTo(svd[1..]);
            svd[88] = (byte)'%'; svd[89] = (byte)'/'; svd[90] = (byte)'E';
            BinaryPrimitives.WriteUInt32LittleEndian(svd[158..], 25);
            BinaryPrimitives.WriteUInt32LittleEndian(svd[166..], 2048);
            for (int i = 0; i < 2; i++)
            {
                var r = original.AsSpan(25 * 2048 + 34 * i, 34); r[0] = 34; r[25] = 2; r[32] = 1; r[33] = (byte)i;
                BinaryPrimitives.WriteUInt32LittleEndian(r[2..], 25);
                BinaryPrimitives.WriteUInt32LittleEndian(r[10..], 2048);
            }
        return original;
    }
}
