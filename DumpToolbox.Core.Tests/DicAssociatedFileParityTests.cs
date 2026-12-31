using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;

namespace DumpToolbox.Core.Tests;

public sealed class DicAssociatedFileParityTests
{
    [Theory]
    [InlineData(1, false, false, false, "none")]
    [InlineData(2, true, false, false, "none")]
    [InlineData(1, false, true, true, "none")]
    [InlineData(2, true, true, false, "none")]
    [InlineData(1, true, false, true, "md5")]
    [InlineData(2, false, true, false, "sha1")]
    [InlineData(1, false, true, true, "missing-associated")]
    public async Task DICAndLoggedIsoKeepSameNameForksSeparateAndRequireAllHashes(
        int mode, bool cooked, bool equalSize, bool reverse, string fault)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-associated-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            byte[] resource = [9, 8, 7, 6], data = equalSize ? [1, 2, 3, 4] : [1, 2, 3, 4, 5, 6, 7];
            var pages = Enumerable.Range(0, 32).Select(_ => new byte[2048]).ToArray();
            var pvd = pages[16]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "TARGET"u8.CopyTo(pvd.AsSpan(40)); Both(pvd.AsSpan(80), 32); Both(pvd.AsSpan(132), 10);
            pvd[120] = pvd[123] = pvd[124] = pvd[127] = 1; pvd[129] = pvd[130] = 8;
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 18); BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), 19);
            Record(pvd.AsSpan(156), 20, 2048, 2, [0]);
            pages[17][0] = 255; "CD001"u8.CopyTo(pages[17].AsSpan(1)); pages[17][6] = 1;
            pages[18][0] = pages[19][0] = 1; BinaryPrimitives.WriteUInt32LittleEndian(pages[18].AsSpan(2), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(pages[18].AsSpan(6), 1); BinaryPrimitives.WriteUInt32BigEndian(pages[19].AsSpan(2), 20);
            BinaryPrimitives.WriteUInt16BigEndian(pages[19].AsSpan(6), 1);
            void DirectoryPage(byte[] page, uint fork, uint normal, bool omit)
            {
                int at = Record(page, 20, 2048, 2, [0]); at += Record(page.AsSpan(at), 20, 2048, 2, [1]);
                foreach (bool associated in reverse ? new[] { false, true } : new[] { true, false })
                {
                    if (associated && omit) continue;
                    at += Record(page.AsSpan(at), associated ? fork : normal, (uint)(associated ? resource.Length : data.Length),
                        associated ? (byte)4 : (byte)0, "FILE.BIN;1"u8.ToArray());
                }
            }
            DirectoryPage(pages[20], 21, 22, false); resource.CopyTo(pages[21], 0); data.CopyTo(pages[22], 0);
            string target = Path.Combine(root, "expected.bin"); byte[] expected = Raw(pages, mode); File.WriteAllBytes(target, expected);
            var sourcePages = pages.Select(b => b.ToArray()).ToArray(); sourcePages[16][574] = (byte)'X';
            Array.Clear(sourcePages[20]); DirectoryPage(sourcePages[20], 28, 29, fault == "missing-associated");
            Array.Clear(sourcePages[21]); Array.Clear(sourcePages[22]); resource.CopyTo(sourcePages[28], 0); data.CopyTo(sourcePages[29], 0);
            sourcePages[31].AsSpan().Fill(0xa7);
            string source = Path.Combine(root, cooked ? "provided.iso" : "provided.bin");
            byte[] original = cooked ? sourcePages.SelectMany(p => p).ToArray() : Raw(sourcePages, mode); File.WriteAllBytes(source, original);
            string logs = Path.Combine(root, "logs"); Directory.CreateDirectory(logs);
            var text = new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TARGET\nVolume Space Size: 32\nPath Table Size: 10\nLocation of Occurrence of Path Table: 18\n");
            text.Append("========== LBA[000018, 0x00012]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            foreach (bool associated in reverse ? new[] { false, true } : new[] { true, false })
                text.Append($"========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {(associated ? 21 : 22)}\nData Length: {(associated ? resource.Length : data.Length)}\nFile Flags: {(associated ? 4 : 0)}\nFullPath: /FILE.BIN\nFile Identifier: FILE.BIN;1\n");
            File.WriteAllText(Path.Combine(logs, "disc_volDesc.txt"), text.ToString());
            var main = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int lba in new[] { 16, 17, 18, 19, 20 })
            {
                main.AppendLine($"========== LBA[{lba:D6}, 0x{lba:X5}]: Main Channel ==========");
                for (int n = 0; n < 2048; n += 16) main.AppendLine($"{n:X4} : " + Convert.ToHexString(pages[lba].AsSpan(n, 16)).Chunk(2).Select(c => new string(c)).Aggregate((a, b) => a + " " + b));
            }
            File.WriteAllText(Path.Combine(logs, "disc_mainInfo.txt"), main.ToString());
            File.WriteAllLines(Path.Combine(logs, "disc_EccEdc.txt"), Enumerable.Range(0, 32).Select(n =>
                $"LBA[{n:D6}, 0x{n:X5}], MSF[00:02:{n:D2}], " + (mode == 1 ? "mode 1" :
                "mode 2 form 1, SubHeader[1](FileNum[00]), [2](ChannelNum[00]), [3](Submode[08])[NoEOF, Form 1], [4](CodingInfo[00])[]")));
            var h = await new HashCalculationService().CalculateAsync(target, new());
            new XDocument(new XElement("datafile", new XElement("game", new XElement("rom", new XAttribute("name", "target.bin"),
                new XAttribute("size", expected.Length), new XAttribute("crc", h.Hashes["CRC32"]),
                new XAttribute("md5", fault == "md5" ? new string('0', 32) : h.Hashes["MD5"]),
                new XAttribute("sha1", fault == "sha1" ? new string('0', 40) : h.Hashes["SHA-1"]))))).Save(Path.Combine(logs, "disc.dat"));
            var imported = await new DicLogImportService().ImportAsync(logs); var i = imported.Inspection;
            var fork = Assert.Single(i.Entries, e => (e.IsoFileFlags & 4) != 0); var normalEntry = Assert.Single(i.Entries, e => e.Path == "/FILE.BIN");
            Assert.NotEqual(fork.Path, normalEntry.Path); Assert.Equal(21u, fork.ExtentLba); Assert.Equal(22u, normalEntry.ExtentLba);
            string files = Path.Combine(root, "extracted"); await new DicDonorImageService().ExtractAllAsync(source, files);
            var svc = new SkeletonResurrectionService(); var folderMatches = await svc.MatchSourcesAsync(i, files, true, true, false);
            bool sourceComplete = fault != "missing-associated";
            Assert.Equal(sourceComplete, folderMatches.ContainsKey(fork.Path)); Assert.True(folderMatches.ContainsKey(normalEntry.Path));
            if (sourceComplete)
            {
                string output = Path.Combine(root, "dic-folder.bin"); await svc.ResurrectAsync(i, folderMatches, output, false);
                Assert.Equal(expected, File.ReadAllBytes(output));
            }
            var donor = await new DicDonorImageService().MatchAsync(i, source, Path.Combine(root, "donor-cache"), false);
            Assert.Equal(sourceComplete, donor.Matches.ContainsKey(fork.Path));
            Assert.True(donor.Matches.ContainsKey(normalEntry.Path));
            Assert.Equal(0, donor.MetadataSectorsApplied); Assert.Equal(0, donor.OptionalExactnessRegionsApplied);
            if (sourceComplete)
            {
                Assert.NotEqual(donor.Matches[fork.Path].SourcePath, donor.Matches[normalEntry.Path].SourcePath);
                Assert.Equal(resource, File.ReadAllBytes(donor.Matches[fork.Path].SourcePath));
                Assert.Equal(data, File.ReadAllBytes(donor.Matches[normalEntry.Path].SourcePath));
                string output = Path.Combine(root, "dic-donor.bin"); await svc.ResurrectAsync(i, donor.Matches, output, false);
                Assert.Equal(expected, File.ReadAllBytes(output));
            }
            string scratch = Path.Combine(root, "shared-scratch"); Directory.CreateDirectory(scratch);
            string baseline = Path.Combine(root, "baseline.bin"); File.Copy(i.EffectiveSkeletonPath, baseline);
            byte[] before = File.ReadAllBytes(baseline); var messages = new List<string>();
            var shared = await DicSourceFileRecoveryService.TryRecoverAsync(i, source, baseline, scratch, new Sink(messages), default);
            bool good = fault == "none"; Assert.Equal(good, shared is not null);
            Assert.Equal(good ? expected : before, File.ReadAllBytes(baseline));
            var result = await new Iso2BinService().ConvertWithDicLogsAsync(source, Path.Combine(root, "logged.bin"), logs, activity: new Sink(messages));
            Assert.Equal(good, result.TargetVerification!.Matched);
            if (good) Assert.Equal(expected, File.ReadAllBytes(result.OutputPath));
            Assert.Equal(original, File.ReadAllBytes(source)); Assert.Empty(Directory.GetDirectories(root, "logged.bin.dic-*"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> b, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
    private static int Record(Span<byte> b, uint lba, uint length, byte flags, byte[] id)
    { int n = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0); b[0] = (byte)n; Both(b[2..], lba); Both(b[10..], length); b[25] = flags; b[28] = b[31] = 1; b[32] = (byte)id.Length; id.CopyTo(b[33..]); return n; }
    private static byte[] Raw(byte[][] pages, int mode)
    { var bytes = new byte[pages.Length * 2352]; for (int n = 0; n < pages.Length; n++) if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, pages[n], bytes.AsSpan(n * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(n, pages[n], 0, 0, 8, 0, bytes.AsSpan(n * 2352, 2352)); return bytes; }
    private sealed class Sink(List<string> messages) : IProgress<string> { public void Report(string s) => messages.Add(s); }
}
