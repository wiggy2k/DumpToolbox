using System.Buffers.Binary;
using System.Text;
using static DumpToolbox.Core.Tests.DicJolietPrimaryExtentTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietSourceDirectoryTimeTests
{
    [Theory]
    [InlineData(1, null)] [InlineData(2, null)]
    [InlineData(1, "shared")] [InlineData(2, "shared")]
    [InlineData(1, "CRC32")] [InlineData(1, "MD5")] [InlineData(2, "SHA-1")]
    [InlineData(1, "no strong hash")] [InlineData(2, "folder artifact")]
    [InlineData(1, "root clock")] [InlineData(2, "capture")]
    [InlineData(1, "partial capture")] [InlineData(2, "native missing")]
    public async Task ContainingFolderClockNeedsNativeEvidencePreservedTimesAndEveryHash(int mode, string? fault)
    {
        string root = Path.Combine(Path.GetTempPath(), "directory-clock-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var pages = Pages(false, false);
            foreach (int lba in new[] { 28, 31, 33 }) SetDirectoryClock(pages[lba], 1);
            string image = Path.Combine(root, "image.bin"), main = Path.Combine(root, "disc_mainInfo.txt"), log = Path.Combine(root, "disc_volDesc.txt"), sources = Path.Combine(root, "files");
            File.WriteAllBytes(image, Raw(pages, mode)); var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int lba in new[] { 16, 17, 20, 22, 28, 31, 33 }) Dump(text, lba, pages[lba]); File.WriteAllText(main, text.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 96\nPath Table Size: 42\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var n in new[] { ("\0", 28), ("WHITE_01", 31), ("WHITE_02", 33) })
                File.AppendAllText(log, $"Length of Directory Identifier: {n.Item1.Length}\nLength of Extended Attribute Record: 0\nPosition of Extent: {n.Item2}\nNumber of Upper Directory: 1\nDirectory Identifier: {n.Item1}\n\n");
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var f in new[] { ("WHITE_01", "white_maroon", 50u, 4), ("WHITE_02", "white_black", 51u, 5) })
            {
                string path = Path.Combine(sources, f.Item2, "A.bin"); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, Enumerable.Repeat((byte)f.Item3, f.Item4).ToArray());
                var e = new SkeletonContentEntry("/" + f.Item1 + "/A.BIN", f.Item3, f.Item4, null, null, RequiresSource: true,
                    RecordingTime: new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: "/" + f.Item1 + "/A.BIN");
                entries.Add(e); matches[e.Path] = new(e, path, "", false, "Generic hash-trial naming candidate: test source", f.Item2 + "/A.bin");
            }
            var i = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 96, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            var current = await new DicLogImportService().ApplyMatchedJolietNamesAsync(i, matches, sources, true); Assert.True(current.Updated);
            var early = new DateTime(1998, 1, 1, 0, 0, 0, DateTimeKind.Utc); var late = early.AddSeconds(1);
            Directory.SetLastWriteTimeUtc(Path.Combine(sources, "white_black"), late);
            Directory.SetLastWriteTimeUtc(Path.Combine(sources, "white_maroon"), early); Directory.SetLastWriteTimeUtc(sources, early);
            byte[] original = File.ReadAllBytes(image), target = original.ToArray(); int user = mode == 1 ? 16 : 24;
            byte[] descriptor = original.AsSpan(17 * 2352 + user, 2048).ToArray(); uint tableLba = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(140));
            byte[] table = original.AsSpan((int)tableLba * 2352 + user, (int)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(132))).ToArray();
            uint? black = null;
            for (int at = 0; at < table.Length;)
            {
                int n = table[at]; uint extent = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at + 2));
                string name = n == 1 ? "" : Encoding.BigEndianUnicode.GetString(table, at + 8, n);
                if (name == "white_black") black = extent;
                byte[] body = original.AsSpan((int)extent * 2352 + user, 2048).ToArray(); SetDirectoryClock(body, (byte)(name == "white_black" ? 1 : 0));
                body.CopyTo(target, (int)extent * 2352 + user); SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan((int)extent * 2352, 2352));
                at += 8 + n + (n & 1);
            }
            Assert.NotNull(black); Assert.Equal((byte)1, target[(int)black!.Value * 2352 + user + 23]);
            string targetFile = Path.Combine(root, "expected.bin"); File.WriteAllBytes(targetFile, target);
            var expected = await new HashCalculationService().CalculateAsync(targetFile, new()); var baseline = await new HashCalculationService().CalculateAsync(image, new());
            i = i with { ExpectedImageCrc32 = fault == "CRC32" ? "00000000" : expected.Hashes["CRC32"], ExpectedImageMd5 = fault == "MD5" ? new string('0', 32) : expected.Hashes["MD5"], ExpectedImageSha1 = fault == "SHA-1" ? new string('0', 40) : expected.Hashes["SHA-1"] };
            if (fault == "no strong hash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (fault == "native missing") i = i with { CompanionPaths = [] };
            if (fault == "root clock") Directory.SetLastWriteTimeUtc(sources, late);
            if (fault == "folder artifact") Directory.SetLastWriteTimeUtc(Path.Combine(sources, "white_black"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
            if (fault == "partial capture")
            {
                byte[] frame = original.AsSpan(29 * 2352, 2352).ToArray(); CdPregapScrambleService.ScrambleSectorInPlace(frame);
                var shifted = new byte[2352]; frame.AsSpan(0, 1328).CopyTo(shifted.AsSpan(1024)); var capture = new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n");
                Dump(capture, 29, shifted); File.AppendAllText(main, capture.ToString()); Assert.True(DicLogImportService.ReadFillEvidence(i, default)[29].Known[70]);
            }
            bool accepted = fault == "shared"
                ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(image, 2, 0, original.Length), matches, sources, current, true, baseline) == true
                : await new DicJolietSourceDirectoryTimeRecoveryService().TryRecoverAsync(i, image, sources, current, baseline) is not null;
            Assert.Equal(fault is null or "shared", accepted); Assert.Equal(accepted ? target : original, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(root, true); }
    }
    static void SetDirectoryClock(byte[] body, byte second)
    { for (int at = 0; at < body.Length;) { int n = body[at]; if (n == 0) { at = (at / 2048 + 1) * 2048; continue; } if ((body[at + 25] & 2) != 0) body[at + 23] = second; at += n; } }
}
