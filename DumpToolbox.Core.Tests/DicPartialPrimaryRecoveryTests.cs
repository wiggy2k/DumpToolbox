using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicPartialPrimaryRecoveryTests
{
    [Theory]
    [InlineData("manifest-ignored", true)][InlineData("ordinary", true)][InlineData("namespace-modified", true)]
    [InlineData("crc", false)][InlineData("md5", false)][InlineData("sha1", false)]
    [InlineData("weak", false)][InlineData("source-missing", false)][InlineData("source-length", false)]
    [InlineData("source-payload", false)][InlineData("image-source", false)][InlineData("outside-root", false)]
    [InlineData("capture-missing", false)][InlineData("capture-conflict", false)]
    [InlineData("few-witnesses", false)][InlineData("long-name", false)][InlineData("associated", false)]
    [InlineData("interleave", false)][InlineData("nonzero-base", false)][InlineData("mode2", false)]
    [InlineData("other-kind", false)][InlineData("mandatory", false)][InlineData("no-primary-files", false)]
    [InlineData("cancelled", false)]
    public async Task OriginalCapturesSelectTheLayoutAndAllHashesMustAccept(string scenario, bool accepted)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-partial-primary-" + Guid.NewGuid().ToString("N"));
        string files = Path.Combine(root, "files"); Directory.CreateDirectory(files);
        try
        {
            const int count = 160;
            var captures = new Dictionary<long, byte[]>();
            byte[] pvd = new byte[2048]; pvd[0] = pvd[6] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1));
            Both(pvd, 80, count); pvd[128] = 0; pvd[129] = 8; pvd[130] = 8;
            byte[] primaryTable = Table(false, [24, 25, 27, 28, 29]);
            byte[] jolietTable = Table(true, [40, 41, 43, 44, 45]);
            Both(pvd, 132, (uint)TableLength(false));
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 20);
            BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), 21);
            Record(pvd, 156, 24, 2048, 2, [0]); captures[16] = pvd;
            byte[] svd = pvd.ToArray(); svd[0] = 2; "%/@"u8.CopyTo(svd.AsSpan(88));
            Both(svd, 132, (uint)TableLength(true));
            BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(140), 22);
            BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(148), 23);
            Record(svd, 156, 40, 2048, 2, [0]); captures[17] = svd;
            byte[] end = new byte[2048]; end[0] = 255; end[6] = 1; "CD001"u8.CopyTo(end.AsSpan(1)); captures[18] = end;
            captures[20] = primaryTable; captures[22] = jolietTable;
            var ordinary = new List<(string Path, uint Lba, byte Value)> { ("/ROOT.DAT", 60, 0x51) };
            for (int n = 0; n < 45; n++) ordinary.Add(($"/A/A{n:D4}.DAT", (uint)(61 + n), (byte)(n + 1)));
            ordinary.Add(("/B/ONE.DAT", 106, 0x61)); ordinary.Add(("/C/ONE.DAT", 107, 0x62));
            string missingName = scenario == "long-name" ? "LONG-NAME.DAT" : "LOST.DAT";
            ordinary.Add(($"/D/{missingName}", 108, 0x71));
            uint[] primaryLocations = [24, 25, 27, 28, 29], secondaryLocations = [40, 41, 43, 44, 45];
            var expectedMetadata = new Dictionary<long, byte[]>(captures);
            for (int index = 0; index < 5; index++)
            {
                string path = index == 0 ? "/" : "/" + (char)('A' + index - 1);
                foreach (bool secondary in new[] { false, true })
                {
                    uint lba = secondary ? secondaryLocations[index] : primaryLocations[index];
                    var records = new List<byte[]> { Make(lba, index == 1 ? 4096u : 2048, 2, [0]),
                        Make(secondary ? 40u : 24u, 2048, 2, [1]) };
                    if (index == 0) for (int child = 1; child < 5; child++)
                        records.Add(Make(secondary ? secondaryLocations[child] : primaryLocations[child], child == 1 ? 4096u : 2048,
                            2, secondary ? Encoding.BigEndianUnicode.GetBytes(((char)('A' + child - 1)).ToString()) : [(byte)('A' + child - 1)]));
                    foreach (var file in ordinary.Where(f => Path.GetDirectoryName(f.Path.Replace('/', Path.DirectorySeparatorChar))!.Replace('\\', '/') == path.TrimEnd('/') || path == "/" && f.Path == "/ROOT.DAT"))
                    {
                        string name = file.Path.Split('/').Last() + ";1";
                        byte flags = scenario == "associated" && index == 4 ? (byte)4 : (byte)0;
                        byte[] record = Make(file.Lba, 1, flags, secondary ? Encoding.BigEndianUnicode.GetBytes(name) : Encoding.ASCII.GetBytes(name));
                        if (scenario == "interleave" && index == 4) record[26] = 1;
                        records.Add(record);
                    }
                    byte[] packed = Pack(records, !secondary);
                    Assert.Equal(index == 1 ? 4096 : 2048, packed.Length);
                    for (int n = 0; n < packed.Length; n += 2048)
                    {
                        byte[] page = packed.AsSpan(n, 2048).ToArray(); expectedMetadata[lba + n / 2048] = page;
                        if (secondary || index != 4) captures[lba + n / 2048] = page;
                    }
                }
            }
            expectedMetadata[21] = Swap(primaryTable, TableLength(false));
            expectedMetadata[23] = Swap(jolietTable, TableLength(true));
            if (scenario == "capture-missing") captures.Remove(45);
            if (scenario == "few-witnesses") { captures.Remove(27); captures.Remove(28); }
            if (scenario == "capture-conflict") captures[25][18] ^= 1;
            var log = new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 160\nPath Table Size: 50\nLocation of Occurrence of Path Table: 20\n");
            for (int n = 0; n < 5; n++)
                log.AppendLine($"========== LBA[000020, 0x00014]: Path Table Record ==========\nLength of Directory Identifier: 1\nLength of Extended Attribute Record: 0\nPosition of Extent: {primaryLocations[n]}\nNumber of Upper Directory: 1\nDirectory Identifier: {(n == 0 ? "\0" : ((char)('A' + n - 1)).ToString())}\n");
            foreach (var file in ordinary.Where(f => !f.Path.StartsWith("/D/")))
                if (scenario != "no-primary-files") log.AppendLine($"========== LBA[000024, 0x00018]: Directory Record ==========\nLength of Directory Record: 44\nExtended Attribute Record Length: 0\nLocation of Extent: {file.Lba}\nData Length: 1\nRecording Date and Time: 2003-08-26T00:00:00+00:00\nFile Flags: 0\nFile Unit Size: 0\nInterleave Gap Size: 0\nFile Identifier: {file.Path.Split('/').Last()};1\nFullPath: {file.Path.Replace('/', '\\')}\n");
            string volPath = Path.Combine(root, "disc_volDesc.txt"), mainPath = Path.Combine(root, "disc_mainInfo.txt");
            File.WriteAllText(volPath, log.ToString()); var dump = new StringBuilder();
            foreach (var pair in captures.OrderBy(p => p.Key)) Dump(dump, pair.Key, pair.Value);
            File.WriteAllText(mainPath, dump.ToString());
            byte[] Image(Dictionary<long, byte[]> metadata, bool includeMissing)
            {
                byte[] image = new byte[count * 2352];
                for (int n = 0; n < count; n++)
                {
                    byte[] page = metadata.GetValueOrDefault(n)?.ToArray() ?? new byte[2048];
                    var source = ordinary.FirstOrDefault(f => f.Lba == n && (includeMissing || !f.Path.StartsWith("/D/")));
                    if (source.Path is not null) page[0] = source.Value;
                    if (scenario == "mode2") SkeletonResurrectionService.BuildMode2Form1Sector(n, page, 0, 0, 8, 0, image.AsSpan(n * 2352, 2352));
                    else SkeletonResurrectionService.BuildMode1Sector(n, page, image.AsSpan(n * 2352, 2352));
                }
                return image;
            }
            byte[] target = Image(expectedMetadata, true), before = Image(captures, false);
            if (scenario == "namespace-modified") { before[24 * 2352 + 80] ^= 0x45; before[40 * 2352 + 90] ^= 0x51; }
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var file in ordinary)
            {
                string path = Path.Combine(files, file.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, [file.Value]);
                if (file.Path.StartsWith("/D/")) continue;
                var entry = new SkeletonContentEntry(file.Path, file.Lba, 1, null, null, RequiresSource: true);
                entries.Add(entry); matches[entry.Path] = new(entry, path, "", false, "ISO9660 exact relative path+filename+size", file.Path.TrimStart('/'));
            }
            string missingFile = Path.Combine(files, "D", missingName);
            if (scenario == "manifest-ignored") File.WriteAllText(Path.Combine(files, ".dumptoolbox_iso_manifest.json"), "{\"Files\":[{\"Path\":\"/D/LOST.DAT\",\"ExtentLba\":9999}]}");
            if (scenario == "source-missing") File.Delete(missingFile);
            if (scenario == "source-length") File.WriteAllBytes(missingFile, [1, 2]);
            if (scenario == "source-payload") File.WriteAllBytes(missingFile, [0x81]);
            if (scenario == "image-source") matches["/ROOT.DAT"] = matches["/ROOT.DAT"] with { SourceImageLba = 0 };
            if (scenario == "outside-root") { string outside = Path.Combine(root, "outside.dat"); File.WriteAllBytes(outside, [0x51]); matches["/ROOT.DAT"] = matches["/ROOT.DAT"] with { SourcePath = outside }; }
            string skeleton = Path.Combine(root, "native.skeleton"), output = Path.Combine(root, "output.bin");
            File.WriteAllBytes(skeleton, before); File.WriteAllBytes(output, before);
            var inspection = new SkeletonInspectionResult(skeleton, "", SkeletonImageKind.Raw2352, 2352, 0, count, entries, "TEST", entries.Count, 0,
                SkeletonSourceKind.DiscImageCreator, Crc32.Compute(target).ToString("x8"), Convert.ToHexString(MD5.HashData(target)),
                Convert.ToHexString(SHA1.HashData(target)), CompanionPaths: [volPath, mainPath]);
            if (scenario == "crc") inspection = inspection with { ExpectedImageCrc32 = "00000000" };
            if (scenario == "md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
            if (scenario == "sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
            if (scenario == "weak") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (scenario == "nonzero-base") inspection = inspection with { BaseLba = 150 };
            if (scenario == "other-kind") inspection = inspection with { SourceKind = SkeletonSourceKind.Redumper };
            if (scenario == "mandatory") inspection = inspection with { DonorRequirements = [new("/OTHER", 150, 1, 1, false, 0, 0, 0, 0, "missing source")] };
            var baseline = await new HashCalculationService().CalculateAsync(output, new());
            if (accepted)
            {
                var evidence = DicLogImportService.ReadPartialPrimaryEvidence(inspection, default);
                Assert.NotNull(evidence);
                var plans = DicPartialPrimaryModel.BuildPlans(evidence, count, default);
                Assert.NotEmpty(plans);
                Assert.All(plans, p => Assert.True(p.ReserveExactFitTerminator));
            }
            var recovery = new DicPartialPrimaryRecoveryService();
            if (scenario == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery.TryRecoverAsync(inspection, matches, files, output, baseline, cancellationToken: new(true)));
            else
            {
                var result = await recovery.TryRecoverAsync(inspection, matches, files, output, baseline);
                Assert.Equal(accepted, result is not null); Assert.Equal(accepted ? target : before, File.ReadAllBytes(output));
            }
            Assert.Equal(before, File.ReadAllBytes(skeleton)); Assert.Empty(Directory.GetDirectories(root, ".dic-partial-primary-*"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Both(byte[] b, int offset, uint value)
    { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset), value); BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(offset + 4), value); }
    private static byte[] Make(uint lba, uint length, byte flags, byte[] name)
    { byte[] r = new byte[33 + name.Length + (name.Length % 2 == 0 ? 1 : 0)]; Record(r, 0, lba, length, flags, name); return r; }
    private static int Record(byte[] data, int offset, uint lba, uint length, byte flags, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var r = data.AsSpan(offset, size); r.Clear();
        r[0] = (byte)size; Both(data, offset + 2, lba); Both(data, offset + 10, length);
        r[18] = 103; r[19] = 8; r[20] = 26; r[25] = flags; r[28] = r[31] = 1; r[32] = (byte)name.Length; name.CopyTo(r[33..]); return size;
    }
    private static byte[] Pack(List<byte[]> records, bool terminator)
    {
        var data = new List<byte>(); foreach (var r in records) { int left = 2048 - data.Count % 2048; if (left < r.Length || terminator && left == r.Length) data.AddRange(new byte[left]); data.AddRange(r); }
        data.AddRange(new byte[(data.Count + 2047) / 2048 * 2048 - data.Count]); return data.ToArray();
    }
    private static int TableLength(bool joliet) => 10 + 4 * (joliet ? 10 : 10);
    private static byte[] Table(bool joliet, uint[] locations)
    {
        byte[] table = new byte[2048]; int offset = 0;
        for (int n = 0; n < locations.Length; n++) { byte[] name = n == 0 ? [0] : joliet ? Encoding.BigEndianUnicode.GetBytes(((char)('A' + n - 1)).ToString()) : [(byte)('A' + n - 1)]; table[offset] = (byte)name.Length; BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(offset + 2), locations[n]); BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(offset + 6), 1); name.CopyTo(table, offset + 8); offset += 8 + name.Length + (name.Length & 1); }
        return table;
    }
    private static byte[] Swap(byte[] table, int size)
    { byte[] result = table.ToArray(); for (int n = 0; n < size; n += 8 + table[n] + (table[n] & 1)) { Array.Reverse(result, n + 2, 4); Array.Reverse(result, n + 6, 2); } return result; }
    private static void Dump(StringBuilder text, long lba, byte[] data)
    { text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel =========="); for (int n = 0; n < data.Length; n += 16) text.AppendLine($"{n:X4} : " + string.Join(" ", data.AsSpan(n, 16).ToArray().Select(b => b.ToString("X2")))); }
}
