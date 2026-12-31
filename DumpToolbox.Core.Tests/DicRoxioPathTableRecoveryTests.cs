using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicRoxioPathTableRecoveryTests
{
    [Theory]
    [InlineData(0, "none")]
    [InlineData(1, "none")]
    [InlineData(2, "none")]
    [InlineData(1, "md5")]
    [InlineData(2, "sha1")]
    [InlineData(0, "missing-svd-capture")]
    [InlineData(1, "occupied")]
    [InlineData(2, "captured-tail")]
    [InlineData(1, "raw-override")]
    [InlineData(1, "wrong-size")]
    public async Task IndependentEndianTailsCombineWithEarlierReconstructedSlack(int mode, string blocker)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        string rules = EofSlackRuleService.ExternalFilePath; byte[]? saved = File.Exists(rules) ? File.ReadAllBytes(rules) : null;
        try
        {
            File.WriteAllText(rules, "[EOF-SlackData-Fix]\nEnabled=true\n[Rule1]\nEnabled=true\nName=Ten-sector buffer\nApplicationContains=EASY CD CREATOR\nSystemIdMatch=*\nDeltaSectors=10\nApplyMode=HashTrial\n");
            int sector = mode == 0 ? 2048 : 2352, user = mode == 0 ? 0 : mode == 1 ? 16 : 24;
            var image = new byte[80 * sector];
            void Put(byte[] into, int lba, byte[] payload)
            {
                if (mode == 0) payload.CopyTo(into, lba * sector);
                else if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payload, into.AsSpan(lba * sector, sector));
                else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, into.AsSpan(lba * sector, sector));
            }
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "EASY CD CREATOR 5.3 (123)"u8.CopyTo(pvd.AsSpan(574)); Both(pvd.AsSpan(158), 20); Both(pvd.AsSpan(166), 2048); Put(image, 16, pvd);
            var svd = (byte[])pvd.Clone(); svd[0] = 2; "%/E"u8.CopyTo(svd.AsSpan(88));
            Both(svd.AsSpan(132), 10); Both(svd.AsSpan(158), 22);
            BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(140), 30); BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(148), 31); Put(image, 17, svd);
            var directory = new byte[2048]; directory[0] = 34; Both(directory.AsSpan(2), 20); Both(directory.AsSpan(10), 2048);
            directory[18] = 123; directory[19] = 7; directory[20] = 13; directory[25] = 2; directory[32] = 1; Put(image, 20, directory);
            byte[] Table(bool big)
            {
                var table = new byte[2048]; table[0] = 1;
                if (big) { BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(2), 22); BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6), 1); }
                else { BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(2), 22); BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(6), 1); }
                return table;
            }
            var little = Table(false); var big = Table(true); Put(image, 30, little); Put(image, 31, big);
            var donor = new byte[2048]; new Random(1917).NextBytes(donor); Put(image, 49, donor);
            var first = new byte[2048]; first.AsSpan(0, 64).Fill(0x71); Put(image, 59, first);
            var second = new byte[2048]; second.AsSpan(0, 32).Fill(0x29); Put(image, 69, second);
            var expected = (byte[])image.Clone(); svd.AsSpan(10).CopyTo(little.AsSpan(10)); directory.AsSpan(10).CopyTo(big.AsSpan(10));
            Put(expected, 30, little); Put(expected, 31, big);
            donor.AsSpan(64).CopyTo(first.AsSpan(64)); Put(expected, 59, first);
            first.AsSpan(32).CopyTo(second.AsSpan(32)); Put(expected, 69, second);
            string path = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"), log = Path.Combine(root, "disc_mainInfo.txt");
            File.WriteAllBytes(path, image); File.WriteAllBytes(target, expected);
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            void Capture(int lba, byte[] payload)
            {
                text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:X5}]: Main Channel ==========");
                for (int at = 0; at < 2048; at += 16) text.AppendLine($"{at:X4} : " + string.Join(" ", payload.AsSpan(at, 16).ToArray().Select(b => b.ToString("X2"))));
            }
            Capture(16, pvd); if (blocker != "missing-svd-capture") Capture(17, svd);
            if (blocker == "captured-tail") Capture(31, image.AsSpan(31 * sector + user, 2048).ToArray());
            File.WriteAllText(log, text.ToString());
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var entries = new List<SkeletonContentEntry> { new("/first.bin", 59, 64, null, null, RequiresSource: false), new("/second.bin", 69, 32, null, null, RequiresSource: false) };
            if (blocker == "occupied") entries.Add(new("/occupied.bin", 31, 2048, null, null, RequiresSource: false));
            var inspection = new SkeletonInspectionResult(path, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                sector, 0, blocker == "wrong-size" ? 81 : 80, entries, "", 2, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], blocker == "md5" ? new string('0', 32) : hashes.Hashes["MD5"], blocker == "sha1" ? new string('0', 40) : hashes.Hashes["SHA-1"])
                { CompanionPaths = [log] };
            if (blocker == "raw-override") inspection = inspection with
            {
                DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [31] = image.AsSpan(31 * sector, sector).ToArray() }
            };
            var recovered = await new DicRoxioPathTableRecoveryService().TryRecoverAsync(inspection, new Dictionary<string, SkeletonSourceMatch>(), path);
            Assert.Equal(blocker == "none", recovered is not null);
            Assert.Equal(blocker == "none" ? expected : image, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(root, "*.roxio-table-candidate"));
        }
        finally { if (saved is null) File.Delete(rules); else File.WriteAllBytes(rules, saved); Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, false, true, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, true, false, false, true)]
    public async Task RequiresReconstructibleSeedAndStrongHashesAndProtectsPayloads(bool raw, bool wrongMd5, bool loggedSeed, bool occupied, bool generatedDirectory)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        string rules = EofSlackRuleService.ExternalFilePath; byte[]? saved = File.Exists(rules) ? File.ReadAllBytes(rules) : null;
        try
        {
            File.WriteAllText(rules, "[EOF-SlackData-Fix]\nEnabled=true\n[Rule1]\nEnabled=true\nName=Ten-sector test buffer\nApplicationContains=EASY CD CREATOR\nSystemIdMatch=*\nDeltaSectors=10\nApplyMode=HashTrial\n");
            int sector = raw ? 2352 : 2048, user = raw ? 24 : 0;
            var image = new byte[64 * sector]; var pvd = new byte[2048];
            pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "EASY CD CREATOR 5.1 (104)"u8.CopyTo(pvd.AsSpan(574)); "TEST_VOLUME"u8.CopyTo(pvd.AsSpan(40));
            Both(pvd.AsSpan(158), 20); Both(pvd.AsSpan(166), 2048); Frame(image, 16, pvd, raw);
            var svd = (byte[])pvd.Clone(); svd[0] = 2; "%/E"u8.CopyTo(svd.AsSpan(88));
            Both(svd.AsSpan(132), 10); Both(svd.AsSpan(158), 22);
            BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(148), 30); Frame(image, 17, svd, raw);
            var directory = new byte[2048];
            if (generatedDirectory)
            {
                directory[0] = 34; Both(directory.AsSpan(2), 22); Both(directory.AsSpan(10), 2048);
                directory[18] = 124; directory[19] = 1; directory[20] = 1; directory[25] = 2; directory[32] = 1;
                Frame(image, 22, directory, raw);
            }
            var table = new byte[2048]; table[0] = 1; BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(2), 22);
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6), 1); Frame(image, 30, table, raw);
            var donor = new byte[2048]; new Random(912).NextBytes(donor); Frame(image, 49, donor, raw);
            var file = new byte[2048]; Array.Fill(file, (byte)0x71, 0, 64); Frame(image, 59, file, raw);
            var expected = (byte[])image.Clone(); (generatedDirectory ? directory : pvd).AsSpan(10).CopyTo(table.AsSpan(10)); Frame(expected, 30, table, raw);
            donor.AsSpan(64).CopyTo(file.AsSpan(64)); Frame(expected, 59, file, raw);
            string path = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"), log = Path.Combine(root, "disc_mainInfo.txt");
            File.WriteAllBytes(path, image); File.WriteAllBytes(target, expected);
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            text.AppendLine("========== LBA[000016, 0x00010]: Main Channel ==========");
            for (int offset = 0; offset < 2048; offset += 16) text.AppendLine($"{offset:X4} : " + string.Join(" ", pvd.AsSpan(offset, 16).ToArray().Select(b => b.ToString("X2"))));
            File.WriteAllText(log, text.ToString());
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var entries = new List<SkeletonContentEntry> { new("/data.bin", 59, 64, null, null, RequiresSource: false) };
            if (occupied) entries.Add(new("/occupied.bin", 30, 2048, null, null, RequiresSource: false));
            var inspection = new SkeletonInspectionResult(path, "", raw ? SkeletonImageKind.Raw2352 : SkeletonImageKind.Cooked2048,
                sector, 0, 64, entries, "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"])
                { CompanionPaths = loggedSeed ? [log] : [] };
            var recovered = await new DicRoxioPathTableRecoveryService().TryRecoverAsync(inspection,
                new Dictionary<string, SkeletonSourceMatch>(), path);
            bool accepted = !wrongMd5 && (loggedSeed || generatedDirectory) && !occupied;
            Assert.Equal(accepted, recovered is not null);
            Assert.Equal(accepted ? expected : image, File.ReadAllBytes(path));
            Assert.Equal(image.AsSpan(30 * sector + user, 10).ToArray(), File.ReadAllBytes(path).AsSpan(30 * sector + user, 10).ToArray());
            Assert.Empty(Directory.GetFiles(root, "*.roxio-table-candidate"));
        }
        finally { if (saved is null) File.Delete(rules); else File.WriteAllBytes(rules, saved); Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> data, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(data, n); BinaryPrimitives.WriteUInt32BigEndian(data[4..], n); }
    private static void Frame(byte[] image, int lba, byte[] data, bool raw)
    {
        if (raw) SkeletonResurrectionService.BuildMode2Form1Sector(lba, data, 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352));
        else data.CopyTo(image, lba * 2048);
    }
}
