using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicMode1XaMetadataRecoveryTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    [InlineData("retained XA")]
    [InlineData("one proof page")]
    [InlineData("unrelated payload")]
    [InlineData("native Mode 2")]
    [InlineData("no strong hash")]
    public async Task UsesNativeRecordEvidenceAndAcceptsOnlyWholeTargetMatches(string obstacle)
    {
        string root = Path.Combine(Path.GetTempPath(), "mode1-xa-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int count = 48; var source = Enumerable.Range(0, count).Select(_ => new byte[2048]).ToArray();
            byte[] Record(string name, int lba, bool dir, bool unicode)
            {
                byte[] id = name.Length == 0 ? [0] : unicode ? Encoding.BigEndianUnicode.GetBytes(name) : Encoding.ASCII.GetBytes(name);
                int tail = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0); var r = new byte[tail + 14];
                r[0] = (byte)r.Length; Both(r, 2, lba); Both(r, 10, 2048); r[25] = dir ? (byte)2 : (byte)0;
                r[28] = 1; r[31] = 1; r[32] = (byte)id.Length; id.CopyTo(r, 33);
                r[tail + 4] = dir ? (byte)0x8D : (byte)0x09; r[tail + 5] = dir ? (byte)0x55 : (byte)0x11;
                r[tail + 6] = (byte)'X'; r[tail + 7] = (byte)'A'; r[tail + 8] = dir ? (byte)0xFF : (byte)0;
                return r;
            }
            void DirectoryPage(int at, int parent, bool unicode, bool child)
            {
                var records = new List<byte[]> { Record("", at, true, unicode), Record("", parent, true, unicode),
                    Record("ONE.TXT;1", 35, false, unicode), Record("TWO.TXT;1", 35, false, unicode) };
                records[1][33] = 1; if (child) records.Add(Record("CHILD", at + 1, true, unicode));
                int pos = 0; foreach (var r in records) { r.CopyTo(source[at], pos); pos += r.Length; }
            }
            DirectoryPage(20, 20, false, true); DirectoryPage(21, 20, false, false);
            DirectoryPage(24, 24, true, true); DirectoryPage(25, 24, true, false);
            foreach (int n in new[] { 16, 17 })
            {
                source[n][0] = n == 16 ? (byte)1 : (byte)2; "CD001"u8.CopyTo(source[n].AsSpan(1)); source[n][6] = 1;
                "CD-RTOS CD-BRIDGE"u8.CopyTo(source[n].AsSpan(8)); "CD-XA001"u8.CopyTo(source[n].AsSpan(1024));
                Both(source[n], 80, count); source[n][129] = 8; source[n][130] = 8;
                var rootRecord = Record("", n == 16 ? 20 : 24, true, false).AsSpan(0, 34).ToArray(); rootRecord[0] = 34;
                rootRecord.CopyTo(source[n], 156); if (n == 17) "%/E"u8.CopyTo(source[n].AsSpan(88));
            }
            source[18][0] = 255; "CD001"u8.CopyTo(source[18].AsSpan(1)); source[18][6] = 1;
            new Random(122).NextBytes(source[35]); var target = source.Select(p => p.ToArray()).ToArray();
            foreach (int n in new[] { 16, 17 }) { target[n].AsSpan(8, 32).Clear(); target[n].AsSpan(1024, 8).Clear(); }
            foreach (int n in new[] { 20, 21, 24, 25 })
                for (int at = 0; target[n][at] != 0; at += target[n][at])
                { int tail = 33 + target[n][at + 32] + (target[n][at + 32] % 2 == 0 ? 1 : 0); target[n].AsSpan(at + tail, 14).Clear(); }
            byte[] Raw(byte[][] pages)
            {
                var bytes = new byte[count * 2352]; for (int n = 0; n < count; n++)
                { var b = new byte[2352]; CdRawSectorCodec.InitializeSector(b, n, 1); pages[n].CopyTo(b, 16); SkeletonResurrectionService.RebuildForm1ProtectionFields(b); b.CopyTo(bytes, n * 2352); } return bytes;
            }
            string image = Path.Combine(root, "image.bin"), iso = Path.Combine(root, "source.iso"), wanted = Path.Combine(root, "target.bin"), log = Path.Combine(root, "disc_mainInfo.txt");
            File.WriteAllBytes(image, Raw(source)); File.WriteAllBytes(iso, source.SelectMany(p => p).ToArray()); File.WriteAllBytes(wanted, Raw(target));
            var dump = new StringBuilder(); foreach (int n in new[] { 16, 17, 20, 21 })
            {
                if (obstacle == "one proof page" && n == 21) continue;
                byte[] page = obstacle == "retained XA" && n == 20 ? source[n] : target[n];
                dump.AppendLine($"========== LBA[{n:D6}, test]: Main Channel ==========");
                for (int off = 0; off < 2048; off += 16)
                    dump.AppendLine($"{off:X4} : {string.Join(' ', page.Skip(off).Take(16).Select(b => b.ToString("X2")))}   .");
            }
            File.WriteAllText(log, dump.ToString()); var hashes = await new HashCalculationService().CalculateAsync(wanted, new());
            var headers = Enumerable.Range(0, count).ToDictionary(n => (long)n, n => { var b = new byte[2352]; CdRawSectorCodec.InitializeSector(b, n, 1); return b.AsSpan(12, 4).ToArray(); });
            if (obstacle == "native Mode 2") headers[10][3] = 2;
            var i = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, count, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], obstacle == "no strong hash" ? null : obstacle == "MD5" ? new string('0', 32) : hashes.Hashes["MD5"],
                obstacle == "no strong hash" ? null : obstacle == "SHA-1" ? new string('0', 40) : hashes.Hashes["SHA-1"], [log], DicRawHeaderOverrides: headers);
            if (obstacle == "unrelated payload") { using var f = File.OpenWrite(image); f.Position = 35 * 2352 + 50; f.WriteByte(0xAA); }
            var before = File.ReadAllBytes(image); var sourceBefore = File.ReadAllBytes(iso);
            var rawDonor = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(i, image, Path.Combine(root, "cache"));
            Assert.Equal(obstacle == "none", rawDonor is not null);
            if (rawDonor is not null) Assert.Equal(File.ReadAllBytes(wanted), File.ReadAllBytes(rawDonor.FilePath));
            Assert.Equal(before, File.ReadAllBytes(image));
            var result = await new DicMode1XaMetadataRecoveryService().TryRecoverAsync(i, image, iso);
            Assert.Equal(obstacle == "none", result is not null);
            Assert.Equal(obstacle == "none" ? File.ReadAllBytes(wanted) : before, File.ReadAllBytes(image));
            Assert.Equal(sourceBefore, File.ReadAllBytes(iso)); Assert.Empty(Directory.GetFiles(root, "*.mode1-xa-metadata"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(byte[] b, int at, int value)
    { BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), value); BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(at + 4), value); }
}
