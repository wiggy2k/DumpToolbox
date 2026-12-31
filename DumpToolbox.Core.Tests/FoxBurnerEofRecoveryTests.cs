using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class FoxBurnerEofRecoveryTests
{
    [Theory]
    [InlineData(1, "", false)]
    [InlineData(2, "", false)]
    [InlineData(1, "MD5", false)]
    [InlineData(1, "SHA-1", false)]
    [InlineData(1, "CRC32", false)]
    [InlineData(1, "", true)]
    public async Task SameFileAndCrossFileSuffixesRequireEveryHashAndPreserveZeroDefault(
        int mode, string wrongHash, bool zeroTarget)
    {
        string root = Path.Combine(Path.GetTempPath(), "foxburner-eof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string ini = EofSlackRuleService.ExternalFilePath;
        byte[]? originalIni = File.Exists(ini) ? File.ReadAllBytes(ini) : null;
        try
        {
            // Exercise an already-installed catalog as well as the image recovery.
            File.WriteAllText(ini, "[EOF-SlackData-Fix]\nEnabled=true\nFormatVersion=8\n");
            var pages = Enumerable.Range(0, 96).Select(_ => new byte[2048]).ToArray();
            pages[16][0] = 1; "CD001"u8.CopyTo(pages[16].AsSpan(1)); pages[16][6] = 1;
            Encoding.ASCII.GetBytes("FOXBURNER").CopyTo(pages[16], 446);
            var random = new Random(918);
            random.NextBytes(pages[49]); random.NextBytes(pages[50]);
            Array.Fill(pages[80], (byte)0x71, 0, 123);
            Array.Fill(pages[81], (byte)0x72, 0, 777);
            byte[] Image()
            {
                var image = new byte[96 * 2352];
                for (int lba = 0; lba < pages.Length; lba++)
                    if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, pages[lba], image.AsSpan(lba * 2352, 2352));
                    else SkeletonResurrectionService.BuildMode2Form1Sector(lba, pages[lba], 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352));
                return image;
            }
            byte[] before = Image();
            if (!zeroTarget)
            {
                pages[49].AsSpan(123).CopyTo(pages[80].AsSpan(123));
                pages[50].AsSpan(777).CopyTo(pages[81].AsSpan(777));
            }
            byte[] expected = Image();
            string imagePath = Path.Combine(root, "rebuilt.bin"), targetPath = Path.Combine(root, "expected.bin");
            File.WriteAllBytes(imagePath, before); File.WriteAllBytes(targetPath, expected);
            var expectedHashes = await new HashCalculationService().CalculateAsync(targetPath, new());
            var wanted = new Dictionary<string, string>(expectedHashes.Hashes);
            if (wrongHash.Length > 0) wanted[wrongHash] = new string('0', wanted[wrongHash].Length);
            var entries = new[]
            {
                new SkeletonContentEntry("/LARGE.DAT", 32, 48 * 2048 + 123, null, null),
                new SkeletonContentEntry("/SHORT.DAT", 81, 777, null, null)
            };
            var inspection = new SkeletonInspectionResult(imagePath, "", SkeletonImageKind.Raw2352, 2352, 0, 96,
                entries, "", 2, 0, SkeletonSourceKind.DiscImageCreator,
                wanted["CRC32"], wanted["MD5"], wanted["SHA-1"]);
            var result = await new DicEofSlackRecoveryService().TryRecoverAsync(inspection,
                new Dictionary<string, SkeletonSourceMatch>(), imagePath);
            Assert.Equal(!zeroTarget && wrongHash.Length == 0, result is not null);
            Assert.Equal(!zeroTarget && wrongHash.Length == 0 ? expected : before, File.ReadAllBytes(imagePath));
            Assert.Empty(Directory.GetFiles(root, "*.combined-eof-candidate"));
            Assert.Equal("[EOF-SlackData-Fix]\nEnabled=true\nFormatVersion=8\n", File.ReadAllText(ini));
        }
        finally
        {
            if (originalIni is null) File.Delete(ini); else File.WriteAllBytes(ini, originalIni);
            Directory.Delete(root, true);
        }
    }
}
