using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietRenamedParentPathTableTests
{
    [Theory]
    [InlineData(1, false, false)] [InlineData(2, false, false)]
    [InlineData(1, true, false)] [InlineData(2, true, false)]
    [InlineData(1, false, true)] [InlineData(2, false, true)]
    public async Task PublicMatchingPreviewRebuildAndRecoveryUseCompletePairedAncestry(int mode, bool nested, bool empty)
        => await Check(mode, nested, empty, "none");

    [Theory]
    [InlineData("contradictory")] [InlineData("missing-parent-anchor")] [InlineData("duplicate-source-parent")]
    [InlineData("geometry")] [InlineData("duplicate-extent")] [InlineData("native-self-missing")]
    [InlineData("unsafe")] [InlineData("nonPT")] [InlineData("capture")]
    [InlineData("md5")] [InlineData("sha1")] [InlineData("nohash")] [InlineData("empty-renamed")]
    public async Task AmbiguousIncompleteUnsafeOrWrongHashInputsPreserveTheImage(string obstacle)
        => await Check(1, false, obstacle == "empty-renamed", obstacle);

    private static async Task Check(int mode, bool nested, bool empty, string obstacle)
    {
        string root = Path.Combine(Path.GetTempPath(), "paired-pt-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "metadata.bin"), rebuilt = Path.Combine(root, "rebuilt.bin"), target = Path.Combine(root, "target.bin"),
                sources = Path.Combine(root, "sources"), log = Path.Combine(root, "disc_volDesc.txt"), main = Path.Combine(root, "disc_mainInfo.txt");
            const string alias = "ALPHAD~1", sourceName = "alpha Documents";
            string emptyAlias = obstacle == "empty-renamed" ? "EMPTY~1" : "EMPTY", emptyName = obstacle == "empty-renamed" ? "Empty Renamed" : "Empty";
            Directory.CreateDirectory(Path.Combine(sources, sourceName)); Directory.CreateDirectory(Path.Combine(sources, "Z"));
            if (nested) Directory.CreateDirectory(Path.Combine(sources, sourceName, "Inner"));
            if (empty) Directory.CreateDirectory(Path.Combine(sources, emptyName));
            var p = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            var primary = new List<(string Name, uint Extent, ushort Parent)> { ("", 28, 1), (alias, 31, 1) };
            if (empty) primary.Add((emptyAlias, 35, 1));
            primary.Add(("Z", 33, 1));
            if (nested) primary.Add(("INNER", 35, 2));
            var supp = new List<(string Name, uint Extent, ushort Parent)> { ("", 29, 1) };
            if (empty) supp.Add((emptyName, 36, 1));
            supp.Add(("Z", 34, 1)); supp.Add((sourceName, 32, 1));
            if (nested) supp.Add(("Inner", 36, 3));
            int primaryBytes = WriteTable(p[20], primary, false, false), suppBytes = WriteTable(p[24], supp, false, true);
            WriteTable(p[22], primary, true, false); WriteTable(p[26], supp, true, true);
            foreach (int lba in new[] { 16, 17 })
            {
                var d = p[lba]; d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Both(d.AsSpan(80), 64); Both(d.AsSpan(132), (uint)(lba == 16 ? primaryBytes : suppBytes));
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), lba == 16 ? 20u : 24u);
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), lba == 16 ? 22u : 26u);
                Record(d.AsSpan(156), lba == 16 ? 28u : 29u, 2048, true, [0]); if (lba == 17) "%/@"u8.CopyTo(d.AsSpan(88));
            }
            p[18][0] = 255; "CD001"u8.CopyTo(p[18].AsSpan(1)); p[18][6] = 1;
            foreach (var node in primary)
            {
                int offset = Record(p[node.Extent], node.Extent, 2048, true, [0]);
                offset += Record(p[node.Extent].AsSpan(offset), primary[node.Parent - 1].Extent, 2048, true, [1]);
                foreach (var child in primary.Skip(1).Where(n => n.Parent == primary.IndexOf(node) + 1))
                    offset += Record(p[node.Extent].AsSpan(offset), child.Extent, 2048, true, Encoding.ASCII.GetBytes(child.Name));
                if (node.Extent == (nested ? 35 : 31) || node.Extent == 33)
                    Record(p[node.Extent].AsSpan(offset), node.Extent == 33 ? 41u : 40u, node.Extent == 33 ? 5u : 4u, false, "ANCHOR.BIN"u8.ToArray());
            }
            foreach (var node in supp)
            {
                int offset = Record(p[node.Extent], node.Extent, 2048, true, [0]);
                Record(p[node.Extent].AsSpan(offset), supp[node.Parent - 1].Extent, 2048, true, [1]);
            }
            var entries = new List<SkeletonContentEntry>();
            foreach (var item in new[] { (Primary: "/" + alias + (nested ? "/INNER" : ""), Source: sourceName + (nested ? "/Inner" : ""), Extent: 40u, Length: 4), (Primary: "/Z", Source: "Z", Extent: 41u, Length: 5) })
            {
                byte[] bytes = Enumerable.Range(0, item.Length).Select(n => (byte)(item.Extent + n)).ToArray();
                string file = Path.Combine(sources, item.Source.Replace('/', Path.DirectorySeparatorChar), "anchor.bin"); File.WriteAllBytes(file, bytes); bytes.CopyTo(p[item.Extent], 0);
                entries.Add(new(item.Primary + "/ANCHOR.BIN", item.Extent, item.Length, Convert.ToHexString(SHA1.HashData(bytes)), null, RequiresSource: true));
            }
            byte[] image = Raw(p, mode); image[60 * 2352 + 14] ^= 1; File.WriteAllBytes(path, image);
            var text = new StringBuilder($"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 64\nPath Table Size: {primaryBytes}\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var n in primary) text.AppendLine($"Length of Directory Identifier: {Math.Max(1, n.Name.Length)}\nLength of Extended Attribute Record: 0\nPosition of Extent: {n.Extent}\nNumber of Upper Directory: {n.Parent}\nDirectory Identifier: {(n.Name.Length == 0 ? "\0" : n.Name)}\n");
            foreach (var node in primary)
            {
                string directory = PrimaryPath(primary, primary.IndexOf(node)); text.AppendLine($"========== LBA[{node.Extent:D6}, 0x{node.Extent:x5}]: Directory Record ==========");
                foreach (var child in primary.Skip(1).Where(n => n.Parent == primary.IndexOf(node) + 1)) text.AppendLine($"Length of Directory Record: {34 + child.Name.Length}\nLocation of Extent: {child.Extent}\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: {child.Name.Length}\nFile Identifier: {child.Name}\nFullPath: {PrimaryPath(primary, primary.IndexOf(child))}\n");
                if (node.Extent == (nested ? 35 : 31) || node.Extent == 33) text.AppendLine($"Length of Directory Record: 44\nLocation of Extent: {(node.Extent == 33 ? 41 : 40)}\nData Length: {(node.Extent == 33 ? 5 : 4)}\nFile Flags: 0\nLength of File Identifier: 10\nFile Identifier: ANCHOR.BIN\nFullPath: {directory.TrimEnd('/')}/ANCHOR.BIN\n");
            }
            File.WriteAllText(log, text.ToString());
            var captures = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (var node in primary)
            {
                captures.AppendLine($"========== LBA[{node.Extent:D6}, 0x{node.Extent:x5}]: Main Channel ==========");
                for (int offset = 0; offset < 2048; offset += 16) captures.AppendLine($"{offset:X4} : " + string.Join(" ", p[node.Extent].AsSpan(offset, 16).ToArray().Select(b => b.ToString("X2"))));
            }
            File.WriteAllText(main, captures.ToString());
            var i = new SkeletonInspectionResult(path, log, SkeletonImageKind.Raw2352, 2352, 0, 64, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                CompanionPaths: [main], DicExactRawSectorOverrides: new Dictionary<long, byte[]> { [60] = image.AsSpan(60 * 2352, 2352).ToArray() },
                DicSupplementaryDirectoryHints: supp.Select((n, index) => new DicSupplementaryDirectoryHint(SourcePath(supp, index), n.Extent, n.Parent, index + 1)).ToArray());
            var rebuilder = new SkeletonResurrectionService(); var matched = await rebuilder.MatchSourcesAsync(i, sources, true, true, false);
            Assert.Equal(entries.Count, matched.Count); var matches = matched.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            var current = new DicJolietNameUpdateResult(true, entries.Count, 0, entries.Count, "ordinary source paths", [])
                { RecordOrdering = JolietRecordOrdering.CaseSensitiveUcs2Identifier, PathTableOrdering = JolietPathTableOrdering.CaseSensitiveUcs2Identifier };
            var importer = new DicLogImportService(); var initial = await importer.PreviewMatchedJolietVariationAsync(i, matches, sources, false,
                new(current.RecordOrdering.Value, current.PathTableOrdering.Value, true, JolietNameShortening.Preserve, false));
            Assert.True(initial.Update.Updated); foreach (var patch in initial.Patches) patch.Replacement.CopyTo(image, (int)patch.Offset); File.WriteAllBytes(path, image);
            await rebuilder.ResurrectAsync(i, matches, rebuilt, false, deferEofRecovery: true); path = rebuilt; i = i with { SkeletonPath = rebuilt };
            image = File.ReadAllBytes(path); var folded = await importer.PreviewMatchedJolietVariationAsync(i, matches, sources, false,
                new(current.RecordOrdering.Value, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier, true, JolietNameShortening.Preserve, false));
            Assert.Equal(new long[] { 24 * 2352, 26 * 2352 }, folded.Patches.Select(p => p.Offset).Order());
            await importer.MaterializeJolietPreviewAsync(path, target, folded); var wanted = await new HashCalculationService().CalculateAsync(target, new());
            i = i with { ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = wanted.Hashes["MD5"], ExpectedImageSha1 = wanted.Hashes["SHA-1"] };
            if (obstacle == "contradictory") matches[entries[1].Path] = matches[entries[1].Path] with { Entry = entries[1] with { IsoOriginalPath = entries[0].Path } };
            if (obstacle == "missing-parent-anchor") { matches.Remove(entries[0].Path); i = i with { Entries = [entries[1]] }; }
            if (obstacle == "duplicate-source-parent") matches[entries[1].Path] = matches[entries[1].Path] with { SourceRelativePath = sourceName + "/other.bin" };
            if (obstacle == "unsafe") matches[entries[0].Path] = matches[entries[0].Path] with { SourceRelativePath = "../alpha Documents/anchor.bin" };
            if (obstacle == "native-self-missing") i = i with { CompanionPaths = null };
            if (obstacle == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 24 } };
            if (obstacle == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) }; if (obstacle == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
            if (obstacle == "nohash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            int u = mode == 1 ? 16 : 24;
            if (obstacle == "geometry") { Both(image.AsSpan(31 * 2352 + u + 10), 4096); SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(31 * 2352, 2352)); }
            if (obstacle == "nonPT") { image[32 * 2352 + u + 18] ^= 1; SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(32 * 2352, 2352)); }
            if (obstacle == "duplicate-extent") foreach (int lba in new[] { 24, 26 }) { if (lba == 24) BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(lba * 2352 + u + 12), 32); else BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(lba * 2352 + u + 12), 32); SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(lba * 2352, 2352)); }
            File.WriteAllBytes(path, image); var baseline = await new HashCalculationService().CalculateAsync(path, new()); var messages = new List<string>();
            bool accepted = obstacle == "none" ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(path, entries.Count, 0, image.Length), matches, sources, current, false, baseline, new Immediate(messages)) == true :
                await new DicJolietPathTableOrderingRecoveryService().TryRecoverAsync(i, path, matches, sources, current, baseline) is not null;
            Assert.Equal(obstacle == "none", accepted); Assert.Equal(accepted ? File.ReadAllBytes(target) : image, File.ReadAllBytes(path));
            if (accepted) Assert.Contains(messages, s => s.Contains("Complete reciprocal source ancestry")); Assert.Empty(Directory.GetFiles(root, "*.path-table-order-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static string PrimaryPath(List<(string Name, uint Extent, ushort Parent)> nodes, int index) => index == 0 ? "/" : PrimaryPath(nodes, nodes[index].Parent - 1).TrimEnd('/') + "/" + nodes[index].Name;
    private static string SourcePath(List<(string Name, uint Extent, ushort Parent)> nodes, int index) => PrimaryPath(nodes, index);
    private static int WriteTable(byte[] output, List<(string Name, uint Extent, ushort Parent)> nodes, bool big, bool unicode)
    { int p = 0; foreach (var n in nodes) { byte[] name = n.Name.Length == 0 ? [0] : (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetBytes(n.Name); int len = 8 + name.Length + (name.Length & 1); var r = output.AsSpan(p, len); r.Clear(); r[0] = (byte)name.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(r[2..], n.Extent); BinaryPrimitives.WriteUInt16BigEndian(r[6..], n.Parent); } else { BinaryPrimitives.WriteUInt32LittleEndian(r[2..], n.Extent); BinaryPrimitives.WriteUInt16LittleEndian(r[6..], n.Parent); } name.CopyTo(r[8..]); p += len; } return p; }
    private static int Record(Span<byte> p, uint extent, uint size, bool dir, byte[] name)
    { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); p = p[..n]; p.Clear(); p[0] = (byte)n; Both(p[2..], extent); Both(p[10..], size); p[18] = 110; p[19] = p[20] = p[28] = p[31] = 1; p[25] = dir ? (byte)2 : (byte)0; p[32] = (byte)name.Length; name.CopyTo(p[33..]); return n; }
    private static void Both(Span<byte> p, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(p, value); BinaryPrimitives.WriteUInt32BigEndian(p[4..], value); }
    private static byte[] Raw(byte[][] data, int mode)
    { byte[] image = new byte[data.Length * 2352]; for (int n = 0; n < data.Length; n++) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, data[n], image.AsSpan(n * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(n, data[n], 0, 0, 8, 0, image.AsSpan(n * 2352, 2352)); } return image; }
    private sealed class Immediate(List<string> messages) : IProgress<string> { public void Report(string value) => messages.Add(value); }
}
