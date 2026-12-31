using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietAccentOrderingRecoveryTests
{
    [Theory]
    [InlineData(1, true)] [InlineData(2, true)] [InlineData(1, false)] [InlineData(2, false)]
    public async Task PublicMatchingRebuildAndRecoveryPermuteOnlyIdenticalRecords(int mode, bool versions)
        => await Check(mode, versions, "none");

    [Theory]
    [InlineData("md5")] [InlineData("sha1")] [InlineData("crc")] [InlineData("nohash")]
    [InlineData("size")] [InlineData("missing")] [InlineData("untrusted")] [InlineData("unsafe")]
    [InlineData("source-image")] [InlineData("source-missing")] [InlineData("current-policy")]
    [InlineData("override")] [InlineData("capture")] [InlineData("raw-capture")]
    [InlineData("zero-fill")] [InlineData("known-partial")] [InlineData("file-record")]
    [InlineData("dot-record")] [InlineData("padding")] [InlineData("table")]
    [InlineData("descriptor")] [InlineData("primary")] [InlineData("payload")]
    [InlineData("suffix")] [InlineData("mode")] [InlineData("budget")]
    [InlineData("no-accent")] [InlineData("no-inversion")] [InlineData("cancel")]
    public async Task UnsupportedOrUnverifiedCandidatePreservesBaseline(string obstacle)
        => await Check(1, true, obstacle);

    [Theory]
    [InlineData("xa-copy")] [InlineData("form2")] [InlineData("capture")]
    [InlineData("known-partial")] [InlineData("file-record")]
    public async Task Mode2GuardsRejectWithoutChangingBaseline(string obstacle)
        => await Check(2, true, obstacle);

    private static async Task Check(int mode, bool versions, string obstacle)
    {
        string root = Path.Combine(Path.GetTempPath(), "accent-order-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string sources = Path.Combine(root, "files"), path = Path.Combine(root, "image.bin"), rebuilt = Path.Combine(root, "rebuilt.bin"),
                target = Path.Combine(root, "target.bin"), log = Path.Combine(root, "disc_volDesc.txt"); Directory.CreateDirectory(sources);
            string accented = obstacle == "no-accent" ? "Eclair.bin" : obstacle == "no-inversion" ? "Àlpha.bin" : "Éclair.bin";
            string other = obstacle == "no-inversion" ? "Ωmega.bin" : "Zebra.bin";
            var payloads = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            foreach (int lba in new[] { 16, 17 })
            {
                var d = payloads[lba]; d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Both(d.AsSpan(80), 64); Both(d.AsSpan(132), 10); BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), lba == 16 ? 20u : 24u);
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), lba == 16 ? 22u : 26u); Record(d.AsSpan(156), lba == 16 ? 28u : 29u, 2048, 2, [0]);
                if (lba == 17) "%/@"u8.CopyTo(d.AsSpan(88));
            }
            payloads[18][0] = 255; "CD001"u8.CopyTo(payloads[18].AsSpan(1)); payloads[18][6] = 1;
            foreach (int lba in new[] { 20, 22, 24, 26 })
            {
                payloads[lba][0] = 1;
                if (lba is 20 or 24) { BinaryPrimitives.WriteUInt32LittleEndian(payloads[lba].AsSpan(2), lba == 20 ? 28u : 29u); payloads[lba][6] = 1; }
                else { BinaryPrimitives.WriteUInt32BigEndian(payloads[lba].AsSpan(2), lba == 22 ? 28u : 29u); payloads[lba][7] = 1; }
            }
            foreach (int lba in new[] { 28, 29 }) { int n = Record(payloads[lba], (uint)lba, 2048, 2, [0]); Record(payloads[lba].AsSpan(n), (uint)lba, 2048, 2, [1]); }
            var entries = new List<SkeletonContentEntry>(); int offset = 68;
            string Primary(string name) => new(name.ToUpperInvariant().Select(c => c is >= 'A' and <= 'Z' or '.' ? c : '_').ToArray());
            foreach (var (alias, name, extent) in new[] { (Primary(accented), accented, 40u), (Primary(other), other, 41u) })
            {
                byte[] data = [(byte)extent, 9, 7, 5]; File.WriteAllBytes(Path.Combine(sources, name), data); data.CopyTo(payloads[extent], 0);
                entries.Add(new("/" + alias, extent, 4, Convert.ToHexString(SHA1.HashData(data)), null, RequiresSource: true));
                offset += Record(payloads[28].AsSpan(offset), extent, 4, 0, Encoding.ASCII.GetBytes(alias));
            }
            var text = new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 64\nPath Table Size: 10\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000020, 0x00014]: Path Table Record ==========\nLength of Directory Identifier: 1\nLength of Extended Attribute Record: 0\nPosition of Extent: 28\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n========== LBA[000028, 0x0001c]: Directory Record ==========\n");
            foreach (var e in entries) text.AppendLine($"Length of Directory Record: {34 + e.Path.Length - 1}\nLocation of Extent: {e.ExtentLba}\nData Length: 4\nFile Flags: 0\nLength of File Identifier: {e.Path.Length - 1}\nFile Identifier: {e.Path[1..]}\nFullPath: {e.Path}\n");
            File.WriteAllText(log, text.ToString()); byte[] image = Raw(payloads, mode); image[60 * 2352 + 14] ^= 1; File.WriteAllBytes(path, image);
            var i = new SkeletonInspectionResult(path, log, SkeletonImageKind.Raw2352, 2352, 0, 64, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                DicExactRawSectorOverrides: new Dictionary<long, byte[]> { [60] = image.AsSpan(60 * 2352, 2352).ToArray() },
                DicSupplementaryDirectoryHints: [new("/", 29, 1, 1)]);
            var resurrection = new SkeletonResurrectionService(); var matched = await resurrection.MatchSourcesAsync(i, sources, true, true, false);
            Assert.Equal(2, matched.Count); var matches = matched.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            var current = new DicJolietNameUpdateResult(true, 2, 0, 2, "validated ordinary paths", [])
            { RecordOrdering = JolietRecordOrdering.CaseSensitiveUcs2Identifier, PathTableOrdering = versions ? JolietPathTableOrdering.CaseSensitiveUcs2Identifier : JolietPathTableOrdering.CaseInsensitiveUcs2Identifier };
            var importer = new DicLogImportService(); var initial = await importer.PreviewMatchedJolietVariationAsync(i, matches, sources, false,
                new(current.RecordOrdering.Value, current.PathTableOrdering.Value, versions, JolietNameShortening.Preserve, false));
            Assert.True(initial.Update.Updated); foreach (var p in initial.Patches) p.Replacement.CopyTo(image, (int)p.Offset); File.WriteAllBytes(path, image);
            await resurrection.ResurrectAsync(i, matches, rebuilt, false, deferEofRecovery: true); path = rebuilt; i = i with { SkeletonPath = rebuilt }; image = File.ReadAllBytes(path);
            var preview = await importer.PreviewMatchedJolietVariationAsync(i, matches, sources, false,
                new(JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier, current.PathTableOrdering.Value, versions, JolietNameShortening.Preserve, false));
            if (obstacle is not ("no-accent" or "no-inversion")) Assert.Equal(new long[] { 29 * 2352 }, preview.Patches.Select(p => p.Offset));
            await importer.MaterializeJolietPreviewAsync(path, target, preview); var wanted = await new HashCalculationService().CalculateAsync(target, new());
            i = i with { ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = wanted.Hashes["MD5"], ExpectedImageSha1 = wanted.Hashes["SHA-1"] };
            int u = mode == 1 ? 16 : 24;
            void Mutate(int lba, int p, byte value) { image[lba * 2352 + u + p] = value; SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(lba * 2352, 2352)); }
            if (obstacle == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
            if (obstacle == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
            if (obstacle == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
            if (obstacle == "nohash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (obstacle == "size") i = i with { SectorCount = 63 };
            if (obstacle == "missing") matches.Remove(entries[0].Path);
            if (obstacle == "untrusted") matches[entries[0].Path] = matches[entries[0].Path] with { MatchMethod = "untrusted filename" };
            if (obstacle == "unsafe") matches[entries[0].Path] = matches[entries[0].Path] with { SourceRelativePath = "../files/" + accented };
            if (obstacle == "source-image") matches[entries[0].Path] = matches[entries[0].Path] with { SourceImageLba = 40 };
            if (obstacle == "source-missing") File.Delete(matches[entries[0].Path].SourcePath);
            if (obstacle == "current-policy") current = current with { RecordOrdering = JolietRecordOrdering.CaseInsensitiveUcs2Identifier };
            if (obstacle == "override") { Encoding.ASCII.GetBytes("NERO").CopyTo(image, 16 * 2352 + u + 574); SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(16 * 2352, 2352)); }
            if (obstacle == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
            if (obstacle == "raw-capture") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [29] = image.AsSpan(29 * 2352, 2352).ToArray() } };
            if (obstacle == "zero-fill") i = i with { DicExactZeroSectorLbas = new HashSet<long> { 29 } };
            if (obstacle == "known-partial")
            {
                string main = Path.Combine(root, "disc_mainInfo.txt"); byte[] scrambled = image.AsSpan(29 * 2352, 2352).ToArray();
                CdPregapScrambleService.ScrambleSectorInPlace(scrambled); byte[] capture = new byte[2352]; scrambled.AsSpan(0, 1328).CopyTo(capture.AsSpan(1024));
                var dump = new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n========== LBA[000029, 0x0001d]: Main Channel ==========\n");
                for (int p = 0; p < capture.Length; p += 16) dump.AppendLine($"{p:X4} : " + string.Join(" ", capture.AsSpan(p, 16).ToArray().Select(b => b.ToString("X2"))));
                File.WriteAllText(main, dump.ToString()); i = i with { CompanionPaths = [main] };
                var evidence = DicLogImportService.ReadFillEvidence(i, default); Assert.True(evidence[29].Known[70]); Assert.False(evidence[29].Known[1900]);
            }
            if (obstacle == "file-record") Mutate(29, 68 + 18, 99);
            if (obstacle == "dot-record") Mutate(29, 18, 99);
            if (obstacle == "padding") Mutate(29, 1800, 99);
            if (obstacle == "table") Mutate(24, 2, 30);
            if (obstacle == "descriptor") Mutate(17, 40, 65);
            if (obstacle == "primary") Mutate(28, 18, 99);
            if (obstacle == "payload") Mutate(40, 0, 99);
            if (obstacle == "suffix")
            {
                int r = 29 * 2352 + u + 68; int length = image[r + 32]; image[r + 33 + length - 1] = (byte)'2'; SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(29 * 2352, 2352));
            }
            if (obstacle == "budget") { Both(image.AsSpan(17 * 2352 + u + 166), 4097 * 2048); SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(17 * 2352, 2352)); }
            if (obstacle == "mode") image[29 * 2352 + 15] = 0;
            if (obstacle == "xa-copy") image[29 * 2352 + 20] ^= 1;
            if (obstacle == "form2") { image[29 * 2352 + 18] |= 32; image[29 * 2352 + 22] |= 32; }
            File.WriteAllBytes(path, image); var baseline = await new HashCalculationService().CalculateAsync(path, new()); var messages = new List<string>();
            if (obstacle == "cancel")
            {
                using var c = new CancellationTokenSource(); c.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicJolietAccentOrderingRecoveryService().TryRecoverAsync(i, path, matches, sources, current, baseline, cancellationToken: c.Token));
                Assert.Equal(image, File.ReadAllBytes(path));
            }
            else
            {
                bool accepted = obstacle == "none" ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(path, 2, 0, image.Length), matches, sources, current, false, baseline, new Immediate(messages)) == true :
                    await new DicJolietAccentOrderingRecoveryService().TryRecoverAsync(i, path, matches, sources, current, baseline) is not null;
                Assert.Equal(obstacle == "none", accepted); Assert.Equal(accepted ? File.ReadAllBytes(target) : image, File.ReadAllBytes(path));
                if (accepted) Assert.Contains(messages, s => s.Contains("JOLIET ACCENT:") ||
                    s == "JOLIET FILE VERSIONS: The candidate matched the image size and every supplied target hash.");
            }
            Assert.Empty(Directory.GetFiles(root, "*.accent-order-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static int Record(Span<byte> p, uint extent, uint size, byte flags, byte[] name)
    { int length = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); p = p[..length]; p.Clear(); p[0] = (byte)length; Both(p[2..], extent); Both(p[10..], size); p[18] = 110; p[19] = p[20] = p[28] = p[31] = 1; p[25] = flags; p[32] = (byte)name.Length; name.CopyTo(p[33..]); return length; }
    private static void Both(Span<byte> p, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(p, value); BinaryPrimitives.WriteUInt32BigEndian(p[4..], value); }
    private static byte[] Raw(byte[][] payloads, int mode)
    { byte[] image = new byte[payloads.Length * 2352]; for (int n = 0; n < payloads.Length; n++) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, payloads[n], image.AsSpan(n * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(n, payloads[n], 0, 0, 8, 0, image.AsSpan(n * 2352, 2352)); } return image; }
    private sealed class Immediate(List<string> messages) : IProgress<string> { public void Report(string message) => messages.Add(message); }
}
