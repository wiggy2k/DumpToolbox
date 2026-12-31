using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietPairedLayoutRecoveryTests
{
    [Theory][InlineData(1)][InlineData(2)]
    public async Task PublicSharedPipelinePermutesPairedBodiesAndParentLinksOnly(int mode) => await Check(mode, "none");

    [Theory]
    [InlineData("md5")][InlineData("sha1")][InlineData("nohash")]
    [InlineData("marker")][InlineData("marker-not-logged")][InlineData("self-not-logged")]
    [InlineData("missing")][InlineData("noidentity")][InlineData("unsafe")]
    [InlineData("capture-dir")][InlineData("capture-table")][InlineData("file-record")]
    [InlineData("padding")][InlineData("nonpermutation")]
    [InlineData("partial")][InlineData("source-size")][InlineData("source-hash")][InlineData("generated")]
    public async Task IncompleteUnsafeDifferentRecordsOrWrongHashesRetainBaseline(string obstacle) => await Check(1, obstacle);

    private static async Task Check(int mode, string obstacle)
    {
        string root = Path.Combine(Path.GetTempPath(), "paired-layout-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "metadata.bin"), rebuilt = Path.Combine(root, "rebuilt.bin"), target = Path.Combine(root, "target.bin"),
                sources = Path.Combine(root, "sources"), log = Path.Combine(root, "disc_volDesc.txt"), main = Path.Combine(root, "disc_mainInfo.txt");
            var primary = new List<(string Name, uint Extent, ushort Parent)> { ("", 28, 1), ("ALPHAD~1", 31, 1), ("BETA", 33, 1), ("ZETA", 35, 1), ("NESTED", 37, 3) };
            var supp = new List<(string Name, uint Extent, ushort Parent)> { ("", 29, 1), ("BETA", 32, 1), ("ZETA", 34, 1), ("alpha Documents", 36, 1), ("nested", 38, 2) };
            var payloads = Enumerable.Range(0, 96).Select(_ => new byte[2048]).ToArray();
            int primaryBytes = WriteTable(payloads[20], primary, false, false), suppBytes = WriteTable(payloads[24], supp, false, true);
            WriteTable(payloads[22], primary, true, false); WriteTable(payloads[26], supp, true, true);
            foreach (int lba in new[] { 16, 17 })
            {
                var d = payloads[lba]; d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Both(d.AsSpan(80), 96); Both(d.AsSpan(132), (uint)(lba == 16 ? primaryBytes : suppBytes));
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), lba == 16 ? 20u : 24u);
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), lba == 16 ? 22u : 26u);
                Record(d.AsSpan(156), lba == 16 ? 28u : 29u, 2048, true, [0]); if (lba == 17) "%/@"u8.CopyTo(d.AsSpan(88));
            }
            "XCD322.1.050"u8.CopyTo(payloads[16].AsSpan(883 + 500));
            payloads[18][0] = 255; "CD001"u8.CopyTo(payloads[18].AsSpan(1)); payloads[18][6] = 1;
            var entries = new List<SkeletonContentEntry>();
            var assignments = new[] { (Primary: "/ALPHAD~1", Source: "alpha Documents", Node: 31u, File: 50u, Length: 4),
                (Primary: "/BETA", Source: "BETA", Node: 33u, File: 51u, Length: 5),
                (Primary: "/ZETA", Source: "ZETA", Node: 35u, File: 52u, Length: 6),
                (Primary: "/BETA/NESTED", Source: "BETA/nested", Node: 37u, File: 53u, Length: 7) };
            foreach (var item in assignments)
            {
                byte[] bytes = Enumerable.Range(0, item.Length).Select(n => (byte)(item.File + n)).ToArray();
                string file = Path.Combine(sources, item.Source.Replace('/', Path.DirectorySeparatorChar), "anchor.bin"); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllBytes(file, bytes); bytes.CopyTo(payloads[item.File], 0);
                entries.Add(new(item.Primary + "/ANCHOR.BIN", item.File, item.Length, Convert.ToHexString(SHA1.HashData(bytes)), null, RequiresSource: true));
            }
            foreach (var node in primary)
            {
                int p = Record(payloads[node.Extent], node.Extent, 2048, true, [0]); p += Record(payloads[node.Extent].AsSpan(p), primary[node.Parent - 1].Extent, 2048, true, [1]);
                foreach (var child in primary.Skip(1).Where(n => n.Parent == primary.IndexOf(node) + 1)) p += Record(payloads[node.Extent].AsSpan(p), child.Extent, 2048, true, Encoding.ASCII.GetBytes(child.Name));
                foreach (var file in assignments.Where(a => a.Node == node.Extent)) Record(payloads[node.Extent].AsSpan(p), file.File, (uint)file.Length, false, "ANCHOR.BIN"u8.ToArray());
            }
            foreach (var node in supp)
            { int p = Record(payloads[node.Extent], node.Extent, 2048, true, [0]); Record(payloads[node.Extent].AsSpan(p), supp[node.Parent - 1].Extent, 2048, true, [1]); }
            byte[] image = Raw(payloads, mode); image[90 * 2352 + 14] ^= 1; File.WriteAllBytes(path, image);
            var text = new StringBuilder($"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 96\nPath Table Size: {primaryBytes}\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var node in primary) text.AppendLine($"Length of Directory Identifier: {Math.Max(1, node.Name.Length)}\nLength of Extended Attribute Record: 0\nPosition of Extent: {node.Extent}\nNumber of Upper Directory: {node.Parent}\nDirectory Identifier: {(node.Name.Length == 0 ? "\0" : node.Name)}\n");
            foreach (var node in primary)
            {
                text.AppendLine($"========== LBA[{node.Extent:D6}, 0x{node.Extent:x5}]: Directory Record ==========");
                foreach (var child in primary.Skip(1).Where(n => n.Parent == primary.IndexOf(node) + 1)) text.AppendLine($"Length of Directory Record: {34 + child.Name.Length}\nLocation of Extent: {child.Extent}\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: {child.Name.Length}\nFile Identifier: {child.Name}\nFullPath: {NodePath(primary, primary.IndexOf(child))}\n");
                foreach (var file in assignments.Where(a => a.Node == node.Extent)) text.AppendLine($"Length of Directory Record: 44\nLocation of Extent: {file.File}\nData Length: {file.Length}\nFile Flags: 0\nLength of File Identifier: 10\nFile Identifier: ANCHOR.BIN\nFullPath: {file.Primary}/ANCHOR.BIN\n");
            }
            File.WriteAllText(log, text.ToString());
            void WriteCaptures(bool descriptor, bool self)
            {
                var capture = new StringBuilder("========== Check Volume Descriptor ==========\n");
                foreach (uint lba in (descriptor ? new uint[] { 16 } : []).Concat(self ? primary.Select(n => n.Extent) : []))
                {
                    capture.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel ==========");
                    for (int p = 0; p < 2048; p += 16) capture.AppendLine($"{p:X4} : " + string.Join(" ", payloads[lba].AsSpan(p, 16).ToArray().Select(b => b.ToString("X2"))));
                }
                File.WriteAllText(main, capture.ToString());
            }
            WriteCaptures(true, true);
            var i = new SkeletonInspectionResult(path, log, SkeletonImageKind.Raw2352, 2352, 0, 96, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                CompanionPaths: [main], DicExactRawSectorOverrides: new Dictionary<long, byte[]> { [90] = image.AsSpan(90 * 2352, 2352).ToArray() });
            var rebuilder = new SkeletonResurrectionService(); var matched = await rebuilder.MatchSourcesAsync(i, sources, true, true, false);
            Assert.Equal(4, matched.Count); var matches = matched.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            var current = new DicJolietNameUpdateResult(true, 4, 0, 4, "ordinary source paths", [])
                { RecordOrdering = JolietRecordOrdering.CaseSensitiveUcs2Identifier, PathTableOrdering = JolietPathTableOrdering.CaseSensitiveUcs2Identifier };
            var importer = new DicLogImportService(); var initial = await importer.PreviewMatchedJolietVariationAsync(i, matches, sources, false,
                new(current.RecordOrdering.Value, current.PathTableOrdering.Value, true, JolietNameShortening.Preserve, false));
            Assert.True(initial.Update.Updated); foreach (var patch in initial.Patches) patch.Replacement.CopyTo(image, (int)patch.Offset); File.WriteAllBytes(path, image);
            await rebuilder.ResurrectAsync(i, matches, rebuilt, false, deferEofRecovery: true); path = rebuilt; i = i with { SkeletonPath = rebuilt }; image = File.ReadAllBytes(path);
            var preview = await importer.PreviewMatchedJolietVariationAsync(i, matches, sources, false,
                new(current.RecordOrdering.Value, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier, true, JolietNameShortening.Preserve, false));
            Assert.Contains(preview.Patches, p => p.Offset == 32 * 2352); Assert.Contains(preview.Patches, p => p.Offset == 38 * 2352);
            await importer.MaterializeJolietPreviewAsync(path, target, preview); var wanted = await new HashCalculationService().CalculateAsync(target, new());
            i = i with { ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = wanted.Hashes["MD5"], ExpectedImageSha1 = wanted.Hashes["SHA-1"] };
            var baseline = await new HashCalculationService().CalculateAsync(path, new());
            Assert.Null(await new DicJolietPathTableOrderingRecoveryService().TryRecoverAsync(i, path, matches, sources, current, baseline)); Assert.Equal(image, File.ReadAllBytes(path));
            if (obstacle == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
            if (obstacle == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
            if (obstacle == "nohash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (obstacle == "marker") { int u = mode == 1 ? 16 : 24; image.AsSpan(16 * 2352 + u + 883 + 500, 12).Clear(); }
            if (obstacle == "marker-not-logged") WriteCaptures(false, true);
            if (obstacle == "self-not-logged") WriteCaptures(true, false);
            if (obstacle == "missing") matches.Remove(entries[0].Path);
            if (obstacle == "noidentity") { matches.Remove(entries[0].Path); i = i with { Entries = entries.Skip(1).ToArray() }; }
            if (obstacle == "unsafe") matches[entries[0].Path] = matches[entries[0].Path] with { SourceRelativePath = "../alpha Documents/anchor.bin" };
            if (obstacle == "capture-dir") i = i with { DicExactMainInfoLbas = new HashSet<long> { 34 } };
            if (obstacle == "capture-table") i = i with { DicExactMainInfoLbas = new HashSet<long> { 24 } };
            int user = mode == 1 ? 16 : 24;
            if (obstacle == "partial")
            {
                var patch = preview.Patches.Single(p => p.Offset == 38 * 2352);
                var bytes = new byte[2048]; var mask = new bool[2048]; bytes[36] = patch.Original[user + 36]; mask[36] = true;
                var known = new Dictionary<long, (byte[] Data, bool[] Known)> { [38] = (bytes, mask) };
                Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i, patch, new HashSet<long> { 38 }, new HashSet<long>(), known));
                Assert.Equal(image, File.ReadAllBytes(path)); return;
            }
            if (obstacle == "source-size") File.AppendAllText(matches[entries[0].Path].SourcePath, "x");
            if (obstacle == "source-hash") File.WriteAllBytes(matches[entries[0].Path].SourcePath, [9, 9, 9, 9]);
            if (obstacle == "generated") matches[entries[0].Path] = matches[entries[0].Path] with { GeneratedPayload = new byte[4] };
            if (obstacle == "file-record") image[36 * 2352 + user + 68 + 18] ^= 1;
            if (obstacle == "padding") image[36 * 2352 + user + 1500] = 9;
            if (obstacle == "nonpermutation")
            {
                byte[] payload = image.AsSpan(36 * 2352 + user, 2048).ToArray(); Both(payload.AsSpan(2), 70);
                if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(70, payload, image.AsSpan(70 * 2352, 2352));
                else SkeletonResurrectionService.BuildMode2Form1Sector(70, payload, 0, 0, 8, 0, image.AsSpan(70 * 2352, 2352));
                // Change the current table's renamed logical directory only; its
                // new native pair still belongs to the original physical range set.
                foreach (int lba in new[] { 24, 26 })
                {
                    int p = lba * 2352 + user; for (int n = 0; n < 3; n++) p += 8 + image[p] + (image[p] & 1);
                    if (lba == 24) BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(p + 2), 70); else BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(p + 2), 70);
                }
                for (int p = 29 * 2352 + user; image[p] != 0; p += image[p])
                    if (image[p + 32] > 1 && Encoding.BigEndianUnicode.GetString(image, p + 33, image[p + 32]) == "alpha Documents") Both(image.AsSpan(p + 2), 70);
            }
            File.WriteAllBytes(path, image); baseline = await new HashCalculationService().CalculateAsync(path, new()); var messages = new List<string>();
            bool accepted = obstacle == "none" ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(path, 4, 0, image.Length), matches, sources, current, false, baseline, new Immediate(messages)) == true :
                await new DicJolietPairedLayoutRecoveryService().TryRecoverAsync(i, path, matches, sources, current, baseline) is not null;
            Assert.Equal(obstacle == "none", accepted); Assert.Equal(accepted ? File.ReadAllBytes(target) : image, File.ReadAllBytes(path));
            if (accepted) Assert.Contains(messages, s => s.StartsWith("JOLIET PAIRED: Logged primary allocations")); Assert.Empty(Directory.GetFiles(root, "*.paired-layout-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NormalizationMasksDirectoryPointersOnlyAndMarkerIsUninterpretedBuildFamily()
    {
        var a = new byte[2048]; int p = Record(a, 20, 2048, true, [0]); Record(a.AsSpan(p), 50, 4, false, "FILE"u8.ToArray());
        var b = (byte[])a.Clone(); Both(b.AsSpan(2), 30);
        Assert.Equal(DicJolietPairedLayoutRecoveryService.NormalizeDirectoryExtents(a), DicJolietPairedLayoutRecoveryService.NormalizeDirectoryExtents(b));
        b[p + 2] ^= 1; Assert.NotEqual(DicJolietPairedLayoutRecoveryService.NormalizeDirectoryExtents(a), DicJolietPairedLayoutRecoveryService.NormalizeDirectoryExtents(b));
        var descriptor = new byte[2048]; descriptor[0] = descriptor[6] = 1; "CD001"u8.CopyTo(descriptor.AsSpan(1)); "XCD322.2.777"u8.CopyTo(descriptor.AsSpan(883 + 500));
        Assert.True(DicJolietPairedLayoutRecoveryService.HasMarker(descriptor)); descriptor[883 + 500] = (byte)'Q'; Assert.False(DicJolietPairedLayoutRecoveryService.HasMarker(descriptor));
    }
    private static string NodePath(List<(string Name, uint Extent, ushort Parent)> nodes, int index) => index == 0 ? "/" : NodePath(nodes, nodes[index].Parent - 1).TrimEnd('/') + "/" + nodes[index].Name;
    private static int WriteTable(byte[] output, List<(string Name, uint Extent, ushort Parent)> nodes, bool big, bool unicode)
    { int p = 0; foreach (var n in nodes) { byte[] name = n.Name.Length == 0 ? [0] : (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetBytes(n.Name); int len = 8 + name.Length + (name.Length & 1); var r = output.AsSpan(p, len); r.Clear(); r[0] = (byte)name.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(r[2..], n.Extent); BinaryPrimitives.WriteUInt16BigEndian(r[6..], n.Parent); } else { BinaryPrimitives.WriteUInt32LittleEndian(r[2..], n.Extent); BinaryPrimitives.WriteUInt16LittleEndian(r[6..], n.Parent); } name.CopyTo(r[8..]); p += len; } return p; }
    private static int Record(Span<byte> p, uint extent, uint size, bool dir, byte[] name)
    { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); p = p[..n]; p.Clear(); p[0] = (byte)n; Both(p[2..], extent); Both(p[10..], size); p[18] = 110; p[19] = p[20] = p[28] = p[31] = 1; p[25] = dir ? (byte)2 : (byte)0; p[32] = (byte)name.Length; name.CopyTo(p[33..]); return n; }
    private static void Both(Span<byte> p, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(p, value); BinaryPrimitives.WriteUInt32BigEndian(p[4..], value); }
    private static byte[] Raw(byte[][] data, int mode)
    { byte[] image = new byte[data.Length * 2352]; for (int n = 0; n < data.Length; n++) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, data[n], image.AsSpan(n * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(n, data[n], 0, 0, 8, 0, image.AsSpan(n * 2352, 2352)); } return image; }
    private sealed class Immediate(List<string> messages) : IProgress<string> { public void Report(string value) => messages.Add(value); }
}
