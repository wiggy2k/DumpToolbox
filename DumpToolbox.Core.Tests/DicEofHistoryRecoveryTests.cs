using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicEofHistoryRecoveryTests
{
    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, true, false)]
    [InlineData(false, false, false, false, true)]
    public async Task EarlierSameFilePrefixNeedsEveryHashAndDoesNotBorrowUnrestoredBytes(
        bool wrongSha, bool captured, bool noStrongHash, bool outsideFile, bool shared)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int count = 3000, end = 2800, used = 4;
            byte[] image = new byte[count * 2352];
            var random = new Random(3187);
            for (int lba = 0; lba < count; lba++)
            {
                byte[] payload = new byte[2048];
                if (lba is >= 100 and < end || outsideFile && lba == 50) random.NextBytes(payload);
                if (lba == 16)
                {
                    payload[0] = 1; "CD001"u8.CopyTo(payload.AsSpan(1)); payload[6] = 1;
                    Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(payload, 8);
                    Encoding.ASCII.GetBytes("EASY CD CREATOR 5.2 (056)").CopyTo(payload, 574);
                }
                SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352));
            }
            byte[] expected = (byte[])image.Clone();
            int prefix = end % 27 * 4 - used;
            var terminal = expected.AsSpan(end * 2352, 2352).ToArray();
            SkeletonResurrectionService.CopyBufferedEofResidue(image.AsSpan((end - 2592) * 2352, 2352), terminal, 24, 24, used, -prefix);
            int history = outsideFile ? 50 : 650;
            image.AsSpan(history * 2352 + 24 + 2048 - (prefix - 8), prefix - 12).CopyTo(terminal.AsSpan(24 + used));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(terminal);
            terminal.CopyTo(expected, end * 2352);
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, image);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, count,
                [new("/ordinary.dat", 100, (end - 100L) * 2048 + used, null, null, RequiresSource: true)], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                ExpectedImageCrc32 = Crc32.Compute(expected).ToString("x8"),
                ExpectedImageMd5 = noStrongHash ? null : Convert.ToHexString(MD5.HashData(expected)),
                ExpectedImageSha1 = noStrongHash ? null : wrongSha ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(expected)),
                DicExactRawSectorOverrides = captured ? new Dictionary<long, byte[]> { [end] = terminal.ToArray() } : null
            };
            var entry = inspection.Entries[0];
            if (shared) inspection = inspection with { Entries = inspection.Entries.Concat(
                [new SkeletonContentEntry("/unmatched-overlap.dat", end, 2048, null, null, RequiresSource: true)]).ToArray() };
            var matches = new Dictionary<string, SkeletonSourceMatch> { [entry.Path] = new(entry, "ordinary.dat", "", false) };
            var result = await new DicEofHistoryRecoveryService().TryRecoverAsync(inspection, matches, path);
            bool success = !(wrongSha || captured || noStrongHash || outsideFile || shared);
            Assert.Equal(success, result is not null);
            Assert.Equal(success ? expected : image, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(root, "*.eof-history-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BoundedOlderCacheWindowCanRecoverOneUnknownWord(bool wrongSha, bool sourceUnavailable)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int end = 2800, used = 4, historyLba = end - 2592 - 1, historyOffset = 1962;
            byte[] image = new byte[3000 * 2352]; var random = new Random(7491);
            for (int lba = 0; lba < 3000; lba++)
            {
                byte[] data = new byte[2048]; if (lba != 16) random.NextBytes(data);
                if (lba == 16)
                {
                    data[0] = 1; "CD001"u8.CopyTo(data.AsSpan(1)); data[6] = 1;
                    Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(data, 8);
                    Encoding.ASCII.GetBytes("EASY CD CREATOR 5.2 (056)").CopyTo(data, 574);
                }
                SkeletonResurrectionService.BuildMode2Form1Sector(lba, data, 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352));
            }
            byte[] expected = (byte[])image.Clone(); int prefix = end % 27 * 4 - used;
            var terminal = expected.AsSpan(end * 2352, 2352).ToArray();
            SkeletonResurrectionService.CopyBufferedEofResidue(image.AsSpan((end - 2592) * 2352, 2352), terminal, 24, 24, used, -prefix);
            image.AsSpan(historyLba * 2352 + 24 + historyOffset, prefix - 12).CopyTo(terminal.AsSpan(24 + used));
            terminal[24 + used] = 0x91; terminal[25 + used] = 0x35;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(terminal); terminal.CopyTo(expected, end * 2352);
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, image);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 3000,
                [new("/current.dat", 2300, 500L * 2048 + used, null, null, RequiresSource: true),
                 new("/earlier.dat", 200, 32L * 2048, null, null, RequiresSource: true)], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            {
                ExpectedImageCrc32 = Crc32.Compute(expected).ToString("x8"),
                ExpectedImageMd5 = Convert.ToHexString(MD5.HashData(expected)),
                ExpectedImageSha1 = wrongSha ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(expected))
            };
            var matches = inspection.Entries.Where(e => !sourceUnavailable || e.Path != "/earlier.dat")
                .ToDictionary(e => e.Path, e => new SkeletonSourceMatch(e, e.Path, "", false));
            var hashes = await new DicEofHistoryRecoveryService().TryRecoverAsync(inspection, matches, path);
            bool success = !wrongSha && !sourceUnavailable;
            Assert.Equal(success, hashes is not null);
            Assert.Equal(success ? expected : image, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(root, "*.eof-history-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
}
