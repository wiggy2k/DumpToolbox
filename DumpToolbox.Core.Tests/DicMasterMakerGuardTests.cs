using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicMasterMakerGuardTests
{
    [Theory]
    [InlineData(1, "match")]
    [InlineData(2, "match")]
    [InlineData(1, "wrong-md5")]
    [InlineData(1, "wrong-sha1")]
    [InlineData(1, "capture")]
    [InlineData(1, "live")]
    [InlineData(1, "nonzero")]
    [InlineData(1, "no-native")]
    [InlineData(1, "different-writer")]
    [InlineData(1, "redumper")]
    public async Task GuardNeedsNativeIdentitySafeGeometryAndAllHashes(int mode, string scenario)
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "baseline.bin"), expected = Path.Combine(dir, "expected.bin"), main = Path.Combine(dir, "disc_mainInfo.txt");
            int user = mode == 1 ? 16 : 24;var before = Image(mode, scenario == "different-writer");
            if (scenario == "nonzero") before[19 * 2352 + user] = 2;
            File.WriteAllBytes(path, before);
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n========== LBA[000016, 0x00010]: Main Channel ==========\n");
            for (int n = 0; n < 2048; n += 16) text.AppendLine($"{n:X4} : " + string.Join(' ', before.Skip(16 * 2352 + user + n).Take(16).Select(b => b.ToString("X2"))));
            File.WriteAllText(main, text.ToString());
            var target = (byte[])before.Clone();Array.Fill(target, (byte)1, 19 * 2352 + user, 2048);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(19 * 2352, 2352));File.WriteAllBytes(expected, target);
            var h = await new HashCalculationService().CalculateAsync(expected, new());
            var i = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 64,
                [new("/PAYLOAD", 20, 4, null, null, RequiresSource: true)], "", 0, 0,
                scenario == "redumper" ? SkeletonSourceKind.Redumper : SkeletonSourceKind.DiscImageCreator)
            {
                CompanionPaths = scenario == "no-native" ? [] : [main],
                DicExactMainInfoLbas = scenario == "capture" ? new HashSet<long> { 19 } : [],
                ExpectedImageCrc32 = h.Hashes["CRC32"], ExpectedImageMd5 = scenario == "wrong-md5" ? new string('0', 32) : h.Hashes["MD5"],
                ExpectedImageSha1 = scenario == "wrong-sha1" ? new string('0', 40) : h.Hashes["SHA-1"]
            };
            if (scenario == "live") i = i with { Entries = [..i.Entries, new("/EARLIER", 19, 2048, null, null, RequiresSource: true)] };
            var baseline = await new HashCalculationService().CalculateAsync(path, new());
            var result = await new DicMasterMakerGuardRecoveryService().TryRecoverAsync(i, path, baseline);
            Assert.Equal(scenario == "match", result is not null);
            Assert.Equal(scenario == "match" ? target : before, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(dir, true); }
    }
    private static byte[] Image(int mode, bool differentWriter)
    {
        var pages = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();var pvd = pages[16];
        pvd[0] = 1;"CD001"u8.CopyTo(pvd.AsSpan(1));pvd[6] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80), 64);BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(84), 64);
        Encoding.ASCII.GetBytes(differentWriter ? "OTHER" : "MASTERMAKER VERSION 99.1").CopyTo(pvd, 574);
        pvd[156] = 34;BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(158), 18);BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(162), 18);
        BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(166), 2048);BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(170), 2048);pvd[181] = 2;pvd[188] = 1;
        pages[17][0] = 255;"CD001"u8.CopyTo(pages[17].AsSpan(1));pages[17][6] = 1;
        var all = new byte[64 * 2352];for (int n = 0; n < 64; n++)
            if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, pages[n], all.AsSpan(n * 2352, 2352));
            else SkeletonResurrectionService.BuildMode2Form1Sector(n, pages[n], 0, 0, 8, 0, all.AsSpan(n * 2352, 2352));
        return all;
    }
}
