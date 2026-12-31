using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public class DicJolietPathTableOrderingRecoveryTests
{
    [Theory]
    [InlineData(1, true, "shared")][InlineData(2, true, "shared")][InlineData(2, false, "shared")]
    [InlineData(1, true, "md5")][InlineData(2, true, "sha1")][InlineData(2, true, "capture")]
    [InlineData(2, true, "missing")][InlineData(2, true, "unproven")][InlineData(2, true, "logged")]
    [InlineData(2, true, "directory")][InlineData(2, true, "nocase")]
    [InlineData(2, true, "layout")]
    [InlineData(2, true, "padding")][InlineData(2, true, "nohash")][InlineData(2, true, "size")]
    [InlineData(2, true, "alias")][InlineData(2, true, "noinversion")]
    [InlineData(1, true, "sjis")][InlineData(2, true, "sjis")][InlineData(1, true, "sjis-md5")]
    public async Task PublicPipelineChangesOnlyTablesWithCompleteLoggedAliasesAndAllHashes(int mode, bool versions, string obstacle)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "output.bin"), target = Path.Combine(root, "target.bin"), sources = Path.Combine(root, "sources"), log = Path.Combine(root, "disc_volDesc.txt");
            Directory.CreateDirectory(sources); Directory.CreateDirectory(Path.Combine(sources, "a")); Directory.CreateDirectory(Path.Combine(sources, "Z"));
            var payloads = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            foreach (int lba in new[] { 16, 17 })
            {
                var p = payloads[lba]; p[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1;
                Both(p.AsSpan(80), 64); Both(p.AsSpan(132), 30); BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(140), lba == 16 ? 20u : 24u);
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(148), lba == 16 ? 22u : 26u); Record(p.AsSpan(156), lba == 16 ? 28u : 29u, 2048, 2, [0]);
                if (lba == 17) "%/@"u8.CopyTo(p.AsSpan(88));
            }
            payloads[18][0] = 255; "CD001"u8.CopyTo(payloads[18].AsSpan(1)); payloads[18][6] = 1;
            foreach (int lba in new[] { 20, 22, 24, 26 })
            {
                bool big = lba is 22 or 26, supp = lba >= 24;
                int p = Table(payloads[lba], supp ? 29u : 28u, [0], big);
                p += Table(payloads[lba].AsSpan(p), supp ? 34u : 31u, supp ? Encoding.BigEndianUnicode.GetBytes("Z") : "A"u8.ToArray(), big);
                Table(payloads[lba].AsSpan(p), supp ? 32u : 33u, supp ? Encoding.BigEndianUnicode.GetBytes("a") : "Z"u8.ToArray(), big);
            }
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var (name, extent) in new[] { ("a", 40u), ("Z", 41u) })
            {
                string source = Path.Combine(sources, name, "anchor.bin"); byte[] bytes = [(byte)extent, 2, 3, 4]; File.WriteAllBytes(source, bytes); bytes.CopyTo(payloads[extent], 0);
                var e = new SkeletonContentEntry("/" + name.ToUpperInvariant() + "/ANCHOR.BIN", extent, 4, null, null, RequiresSource: true,
                    RecordingTime: new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero)); entries.Add(e);
                matches[e.Path] = new(e, source, "", false, "Joliet path -> DIC primary ISO9660 record + exact size", name + "/anchor.bin");
            }
            foreach (int lba in new[] { 28, 29, 31, 32, 33, 34 })
            {
                bool supp = lba is 29 or 32 or 34; uint parent = lba is 28 or 29 ? (uint)lba : supp ? 29u : 28u;
                int p = Record(payloads[lba], (uint)lba, 2048, 2, [0]); p += Record(payloads[lba].AsSpan(p), parent, 2048, 2, [1]);
                if (lba == 28) { p += Record(payloads[lba].AsSpan(p), 31, 2048, 2, "A"u8.ToArray()); Record(payloads[lba].AsSpan(p), 33, 2048, 2, "Z"u8.ToArray()); }
                else if (!supp) Record(payloads[lba].AsSpan(p), lba == 31 ? 40u : 41u, 4, 0, "ANCHOR.BIN"u8.ToArray());
            }
            var image = new byte[64 * 2352];
            for (int n = 0; n < 64; n++)
            {
                BuildFrame(image, n, payloads[n], mode);
            }
            image[60 * 2352 + 14] ^= 1; File.WriteAllBytes(path, image);
            string tableLog = "========== LBA[000020, 0x00014]: Path Table Record ==========\n";
            foreach (var (name, extent) in new[] { ("\0", 28), ("A", 31), ("Z", 33) })
                tableLog += $"Length of Directory Identifier: 1\nLength of Extended Attribute Record: 0\nPosition of Extent: {extent}\nNumber of Upper Directory: 1\nDirectory Identifier: {name}\n\n";
            string directoryLog = "========== LBA[000028, 0x0001c]: Directory Record ==========\n";
            foreach (var (name, extent) in new[] { ("A", 31), ("Z", 33) })
                directoryLog += $"Length of Directory Record: 34\nLocation of Extent: {extent}\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: {name}\nFullPath: /{name}\n";
            foreach (var (name, extent, file) in new[] { ("A", 31, 40), ("Z", 33, 41) })
                directoryLog += $"========== LBA[{extent:000000}, 0x{extent:x5}]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {file}\nData Length: 4\nFile Flags: 0\nLength of File Identifier: 10\nFile Identifier: ANCHOR.BIN\nFullPath: /{name}/ANCHOR.BIN\n";
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 64\nPath Table Size: 30\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n" + tableLog + directoryLog);
            var i = new SkeletonInspectionResult(path, log, SkeletonImageKind.Raw2352, 2352, 0, 64, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator)
                { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [60] = image.AsSpan(60 * 2352, 2352).ToArray() },
                    DicSupplementaryDirectoryHints = obstacle == "layout" ? null : [new("/", 29, 1, 1), new("/Z", 34, 1, 2), new("/a", 32, 1, 3)] };
            var current = new DicJolietNameUpdateResult(true, 2, 0, 2, "ordinary sources", [])
                { RecordOrdering = JolietRecordOrdering.CaseSensitiveUcs2Identifier, PathTableOrdering = JolietPathTableOrdering.CaseSensitiveUcs2Identifier };
            if (obstacle.StartsWith("sjis")) current = current with { RecordOrdering = JolietRecordOrdering.ShiftJisByteOrder, PathTableOrdering = JolietPathTableOrdering.ShiftJisByteOrder };
            var importer = new DicLogImportService();
            var initial = await importer.PreviewMatchedJolietVariationAsync(i, matches, sources, false,
                new(current.RecordOrdering.Value, current.PathTableOrdering.Value, versions, JolietNameShortening.Preserve, false));
            Assert.True(initial.Update.Updated); foreach (var p in initial.Patches) p.Replacement.CopyTo(image, (int)p.Offset); File.WriteAllBytes(path, image);
            Assert.Equal(payloads[20].AsSpan(0, 30).ToArray(), DicLogImportService.ReadLoggedPrimaryPathTable(i, default));
            var preview = await importer.PreviewMatchedJolietVariationAsync(i, matches, sources, false,
                new(current.RecordOrdering.Value, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier, versions, JolietNameShortening.Preserve, false));
            if (obstacle == "layout") Assert.Contains(preview.Patches, p => p.Offset is not (24 * 2352 or 26 * 2352));
            else Assert.Equal(new long[] { 24 * 2352, 26 * 2352 }, preview.Patches.Select(p => p.Offset).OrderBy(n => n));
            await importer.MaterializeJolietPreviewAsync(path, target, preview); var wanted = await new HashCalculationService().CalculateAsync(target, new());
            i = i with { ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = obstacle is "md5" or "sjis-md5" ? new string('0', 32) : wanted.Hashes["MD5"],
                ExpectedImageSha1 = obstacle == "sha1" ? new string('0', 40) : wanted.Hashes["SHA-1"] };
            if (obstacle == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 24 } };
            if (obstacle == "missing") matches.Remove(entries[0].Path);
            if (obstacle == "unproven") matches[entries[0].Path] = matches[entries[0].Path] with { MatchMethod = "unproven source" };
            if (obstacle == "logged") File.WriteAllText(log, File.ReadAllText(log).Replace("Directory Identifier: A", "Directory Identifier: B"));
            if (obstacle == "directory") { int u = mode == 1 ? 16 : 24; image[32 * 2352 + u + 18] ^= 1; File.WriteAllBytes(path, image); }
            if (obstacle == "nocase") current = current with { PathTableOrdering = JolietPathTableOrdering.CaseInsensitiveUcs2Identifier };
            if (obstacle == "padding") { image[24 * 2352 + (mode == 1 ? 16 : 24) + 1000] = 99; File.WriteAllBytes(path, image); }
            if (obstacle == "nohash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (obstacle == "size") i = i with { SectorCount = 63 };
            if (obstacle == "alias")
            {
                File.WriteAllText(log, File.ReadAllText(log).Replace("Directory Identifier: A", "Directory Identifier: B"));
                foreach (int lba in new[] { 20, 22 }) image[lba * 2352 + (mode == 1 ? 16 : 24) + 18] = (byte)'B'; File.WriteAllBytes(path, image);
            }
            if (obstacle == "noinversion")
            {
                foreach (int lba in new[] { 24, 26 })
                { int u = lba * 2352 + (mode == 1 ? 16 : 24); Encoding.BigEndianUnicode.GetBytes("A").CopyTo(image, u + 18); Encoding.BigEndianUnicode.GetBytes("Z").CopyTo(image, u + 28); }
                File.WriteAllBytes(path, image);
            }
            var baseline = await new HashCalculationService().CalculateAsync(path, new()); var messages = new List<string>();
            bool accepted = obstacle is "shared" or "sjis" ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(path, 2, 0, image.Length), matches, sources, current, false, baseline, new ImmediateProgress(messages)) == true :
                await new DicJolietPathTableOrderingRecoveryService().TryRecoverAsync(i, path, matches, sources, current, baseline) is not null;
            Assert.Equal(obstacle is "shared" or "sjis", accepted); Assert.Equal(accepted ? File.ReadAllBytes(target) : image, File.ReadAllBytes(path));
            if (accepted) Assert.Contains(messages, s => s.Contains("Complete logged stable aliases support independent casefolded path-table order"));
            Assert.Empty(Directory.GetFiles(root, "*.path-table-order-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory][InlineData(1)][InlineData(2)]
    public void ProtectionAcceptsOnlyForm1TablesAndRetainsCaptureAndKnownBytes(int mode)
    {
        var before = new byte[2352]; before[15] = (byte)mode; if (mode == 2) before[18] = before[22] = 8;
        int u = mode == 1 ? 16 : 24; var after = (byte[])before.Clone(); after[u + 70] = 7;
        var i = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352, 2352, 0, 64, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
        var patch = new ImageBytePatch(24 * 2352, before, after); var tables = new HashSet<long> { 24 }; var primary = new HashSet<long>();
        var known = new Dictionary<long, (byte[] Data, bool[] Known)>();
        Assert.True(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i, patch, tables, primary, known));
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i, patch, new HashSet<long>(), primary, known));
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i, patch, tables, new HashSet<long> { 24 }, known));
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i with { DicExactMainInfoLbas = tables }, patch, tables, primary, known));
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [24] = before } }, patch, tables, primary, known));
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i with { DicExactZeroSectorLbas = tables }, patch, tables, primary, known));
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i with { DicFill55ExceptHeaderLbas = tables }, patch, tables, primary, known));
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i with { Entries = [new("/file", 24, 4, null, null)] }, patch, tables, primary, known));
        var data = new byte[2048]; var mask = new bool[2048]; mask[70] = true; known[24] = (data, mask);
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i, patch, tables, primary, known));
        known.Clear(); after[14] ^= 1;
        Assert.False(DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(i, patch, tables, primary, known));
        if (mode == 2) { after[14] ^= 1; after[18] |= 32; Assert.Equal(-1, DicJolietPathTableOrderingRecoveryService.PayloadOffset(after)); }
    }
    static int Table(Span<byte> p, uint extent, byte[] name, bool big)
    { int n = 8 + name.Length + (name.Length & 1); p = p[..n]; p.Clear(); p[0] = (byte)name.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(p[2..], extent); p[7] = 1; } else { BinaryPrimitives.WriteUInt32LittleEndian(p[2..], extent); p[6] = 1; } name.CopyTo(p[8..]); return n; }
    static int Record(Span<byte> p, uint extent, uint size, byte flags, byte[] name)
    { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); p = p[..n]; p.Clear(); p[0] = (byte)n; Both(p[2..], extent); Both(p[10..], size); p[18] = 110; p[19] = p[20] = p[28] = p[31] = 1; p[25] = flags; p[32] = (byte)name.Length; name.CopyTo(p[33..]); return n; }
    static void Both(Span<byte> p, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(p, value); BinaryPrimitives.WriteUInt32BigEndian(p[4..], value); }
    static void BuildFrame(byte[] image, int n, byte[] data, int mode)
    {
        var frame = image.AsSpan(n * 2352, 2352); SkeletonResurrectionService.BuildMode1Sector(n, data, frame);
        if (mode == 2) { frame[15] = 2; frame.Slice(16).Clear(); frame[18] = frame[22] = 8; data.CopyTo(frame[24..]); SkeletonResurrectionService.RebuildForm1ProtectionFields(frame); }
    }
    sealed class ImmediateProgress(List<string> messages) : IProgress<string> { public void Report(string value) => messages.Add(value); }
}
