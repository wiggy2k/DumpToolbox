namespace DumpToolbox.Core.Tests;

public sealed class DicNativeTrackOriginRecoveryTests
{
    [Theory]
    [InlineData(1, "match")][InlineData(2, "match")]
    [InlineData(1, "md5")][InlineData(1, "sha1")][InlineData(1, "no-strong-hash")]
    [InlineData(1, "gap")][InlineData(1, "duplicate")][InlineData(1, "partial")]
    [InlineData(1, "msf")][InlineData(1, "zero-origin")][InlineData(1, "noncanonical")]
    [InlineData(2, "xa-conflict")]
    public async Task CompleteNativeSequenceRequiresAllHashesAndCanonicalSource(int mode, string fault)
    {
        string root = Path.Combine(Path.GetTempPath(), "native-origin-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int count = 16; int origin = fault == "zero-origin" ? 0 : 338700;
            byte[] before = new byte[count * 2352], targetBytes = new byte[count * 2352]; var lines = new List<string>(); var random = new Random(501);
            for (int n = 0; n < count; n++)
            {
                var frame = new byte[2352]; byte[] payload = new byte[2048]; random.NextBytes(payload);
                if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, payload, frame);
                else SkeletonResurrectionService.BuildMode2Form1Sector(n, payload, 7, 3, 8, 1, frame);
                frame.CopyTo(before, n * 2352); CdRawSectorCodec.WriteSectorAddress(origin + n, frame);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(frame); frame.CopyTo(targetBytes, n * 2352);
                int time = origin + n + 150;
                lines.Add($"LBA[{origin + n:D6}, 0x{origin + n:x5}], MSF[{time / 4500:D2}:{time / 75 % 60:D2}:{time % 75:D2}], mode {(mode == 1 ? "1" : "2 form 1")}");
            }
            if (fault == "gap") lines.RemoveAt(4);
            if (fault == "duplicate") lines[4] = lines[3];
            if (fault == "partial") lines.RemoveAt(lines.Count - 1);
            if (fault == "msf") lines[0] = lines[0].Replace("75:18:00", "75:18:01");
            if (fault == "noncanonical") before[2064] ^= 1;
            if (fault == "xa-conflict") before[20] ^= 1;
            string image = Path.Combine(root, "candidate.bin"), log = Path.Combine(root, "disc_EccEdc.txt"), targetPath = Path.Combine(root, "target.bin");
            File.WriteAllBytes(image, before); File.WriteAllBytes(targetPath, targetBytes); File.WriteAllLines(log, lines);
            var hashes = await new HashCalculationService().CalculateAsync(targetPath, new());
            var target = new HashTarget(targetBytes.Length, Convert.ToUInt32(hashes.Hashes["CRC32"], 16),
                fault == "no-strong-hash" ? null : fault == "md5" ? new string('0', 32) : hashes.Hashes["MD5"],
                Sha1: fault == "no-strong-hash" ? null : fault == "sha1" ? new string('0', 40) : hashes.Hashes["SHA-1"]);
            var result = await new DicNativeTrackOriginRecoveryService().TryRecoverAsync(image, log, target);
            if (fault == "match") { Assert.NotNull(result); Assert.Equal(targetBytes, File.ReadAllBytes(image)); }
            else { Assert.Null(result); Assert.Equal(before, File.ReadAllBytes(image)); }
            Assert.Empty(Directory.GetFiles(root, "*.native-origin"));
        }
        finally { Directory.Delete(root, true); }
    }
}
