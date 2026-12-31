using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietRecordOnlyRecoveryTests
{
    [Theory]
    [InlineData(1, false)][InlineData(2, false)]
    [InlineData(1, true)][InlineData(2, true)]
    public async Task RecordOnlyRecoveryUsesOwnedCellsAcrossSeparateNamespaces(int mode, bool stemOrdering)
    {
        using var f = await Fixture.Create(mode, separate: true);
        var current = stemOrdering ? f.Current with { RecordOrdering = JolietRecordOrdering.CaseSensitiveFilenameStemIdentifier } : f.Current;
        var messages = new List<string>();
        var actual = await new DicJolietRecordOnlyRecoveryService().TryRecoverAsync(f.Inspection, f.Image,
            f.Matches, f.Sources, current, f.Baseline, new Sink(messages));
        Assert.True(actual is not null, string.Join(" | ", messages));
        Assert.Equal(f.Target, File.ReadAllBytes(f.Image));
        Assert.Equal(f.Inspection.ExpectedImageCrc32, actual!.Hashes["CRC32"], ignoreCase: true);
        Assert.Equal(f.Inspection.ExpectedImageMd5, actual.Hashes["MD5"], ignoreCase: true);
        Assert.Equal(f.Inspection.ExpectedImageSha1, actual.Hashes["SHA-1"], ignoreCase: true);
    }

    [Theory][InlineData(1)][InlineData(2)]
    public async Task NativeOrderCanReplaceCompatibilityFilenameBaselineWithoutChangingTables(int mode)
    {
        using var f = await Fixture.Create(mode, separate: true);
        var current = f.Current with { RecordOrdering = JolietRecordOrdering.CompatibilityFilenameCaseInsensitiveIdentifier };
        var actual = await new DicJolietRecordOnlyRecoveryService().TryRecoverAsync(f.Inspection, f.Image,
            f.Matches, f.Sources, current, f.Baseline);
        Assert.NotNull(actual);
        Assert.Equal(f.Target, File.ReadAllBytes(f.Image));
    }

    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "casefold")][InlineData(2, "casefold")]
    [InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "capture")][InlineData(2, "missing")]
    [InlineData(1, "source")][InlineData(2, "unknown-native")]
    [InlineData(1, "framing")][InlineData(2, "no-strong")]
    [InlineData(1, "redumper")][InlineData(2, "record-policy")]
    [InlineData(1, "primary-role")][InlineData(2, "primary-role")]
    public async Task CapturedRecordOrderIsIndependentOfTablesAndLocations(int mode, string fault)
    {
        using var f = await Fixture.Create(mode, fault == "primary-role");
        var i = f.Inspection; var current = f.Current;
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
        if (fault == "missing") f.Matches.Remove(f.Matches.Keys.First());
        if (fault == "source") File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]);
        if (fault == "unknown-native") i = i with { CompanionPaths = [] };
        if (fault == "framing") i = i with { NoEdcLbas = new HashSet<long> { 29 } };
        if (fault == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "redumper") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        if (fault == "record-policy") current = current with { RecordOrdering = JolietRecordOrdering.PreservePrimaryRecordOrder };
        if (fault == "casefold") current = current with { RecordOrdering = JolietRecordOrdering.CaseInsensitiveUcs2Identifier };
        var messages = new List<string>();
        bool accepted = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 2, 0, f.Before.Length), f.Matches, f.Sources, current, false, f.Baseline, new Sink(messages)) == true
            : await new DicJolietRecordOnlyRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, current, f.Baseline, new Sink(messages)) is not null;
        Assert.True(accepted == (fault is "direct" or "shared" or "casefold"), string.Join(" | ", messages));
        Assert.Equal(accepted ? f.Target : f.Before, File.ReadAllBytes(f.Image));
        if (accepted) Assert.Contains(messages, s => s.StartsWith("JOLIET RECORD ONLY MATCHED:") ||
            fault == "shared" && s == "JOLIET FILE VERSIONS: The candidate matched the image size and every supplied target hash.");
        Assert.Empty(Directory.GetFiles(f.Root, "*.record-only-candidate"));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task ChangedSourceOrCancellationCannotPromote(bool cancel)
    {
        using var f = await Fixture.Create(1); using var stop = new CancellationTokenSource(); bool reached = false;
        var progress = new Callback(s =>
        {
            if (!s.StartsWith("JOLIET RECORD ONLY:")) return;
            reached = true;
            if (cancel) stop.Cancel(); else File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]);
        });
        var task = new DicJolietRecordOnlyRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); else Assert.Null(await task);
        Assert.True(reached); Assert.Equal(f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.record-only-candidate"));
    }

    internal sealed class Fixture : IDisposable
    {
        public string Root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        public string Image = "", Sources = "";
        public byte[] Before = [], Target = [];
        public SkeletonInspectionResult Inspection = null!;
        public Dictionary<string, SkeletonSourceMatch> Matches = [];
        public HashCalculationResult Baseline = null!;
        public DicJolietNameUpdateResult Current = new(true, 2, 0, 2, "ordinary source ancestry", [])
        { RecordOrdering = JolietRecordOrdering.CaseSensitiveUcs2Identifier, PathTableOrdering = JolietPathTableOrdering.CaseInsensitiveUcs2Identifier };
        public static async Task<Fixture> Create(int mode, bool primaryRoleFault = false, bool folded = false, bool separate = false)
        {
            var f = new Fixture(); Directory.CreateDirectory(f.Root);
            f.Image = Path.Combine(f.Root, "baseline.bin"); f.Sources = Path.Combine(f.Root, "sources");
            string main = Path.Combine(f.Root, "disc_mainInfo.txt"), log = Path.Combine(f.Root, "disc_volDesc.txt"), targetPath = Path.Combine(f.Root, "target.bin");
            var pages = DicJolietPrimaryExtentTests.Pages(true, false);
            pages[19] = pages[18].ToArray(); pages[18] = pages[17].ToArray(); pages[17] = pages[16].ToArray();
            pages[16][2035] = 0x9e;
            if (primaryRoleFault) pages[17][8] ^= 1;
            if (folded) { FoldPages(pages, false); f.Current = f.Current with { PathTableOrdering = JolietPathTableOrdering.CaseSensitiveUcs2Identifier }; }
            var target = pages.Select(p => p.ToArray()).ToArray();
            if (folded) FoldPages(target, true);
            else {
            target[29].AsSpan(68).Clear();
            int at = 68;
            at += DicJolietPrimaryExtentTests.Record(target[29].AsSpan(at), 32, 2048, true, Encoding.BigEndianUnicode.GetBytes("white_maroon"));
            DicJolietPrimaryExtentTests.Record(target[29].AsSpan(at), 34, 2048, true, Encoding.BigEndianUnicode.GetBytes("white_black"));
            }
            if (separate) { SeparateNamespaces(pages); SeparateNamespaces(target); }
            f.Before = DicJolietPrimaryExtentTests.Raw(pages, mode);
            f.Target = DicJolietPrimaryExtentTests.Raw(target, mode); File.WriteAllBytes(f.Image, f.Before); File.WriteAllBytes(targetPath, f.Target);
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int lba in new[] { 16, 17, 18, 20, 22, 28, 31, 33 }) DicJolietPrimaryExtentTests.Dump(text, lba, pages[lba]);
            File.WriteAllText(main, text.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 96\nPath Table Size: 42\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var node in new[] { (Name: "\0", Lba: 28), (Name: "WHITE_01", Lba: 31), (Name: "WHITE_02", Lba: 33) })
                File.AppendAllText(log, $"Length of Directory Identifier: {node.Name.Length}\nLength of Extended Attribute Record: 0\nPosition of Extent: {node.Lba}\nNumber of Upper Directory: 1\nDirectory Identifier: {node.Name}\n\n");
            var entries = new List<SkeletonContentEntry>();
            foreach (var file in new[] { (Primary: "WHITE_01", Source: "white_maroon", Lba: 50u, Length: 4), (Primary: "WHITE_02", Source: "white_black", Lba: 51u, Length: 5) })
            {
                string sourceName = folded && file.Source == "white_maroon" ? "White_maroon" : file.Source;
                string path = Path.Combine(f.Sources, sourceName, "A.bin"); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                byte[] bytes = Enumerable.Repeat((byte)file.Lba, file.Length).ToArray(); File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, new DateTime(1998, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                var entry = new SkeletonContentEntry("/" + file.Primary + "/A.BIN", file.Lba, file.Length, Convert.ToHexString(SHA1.HashData(bytes)), null, RequiresSource: true, RecordingTime: new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: "/" + file.Primary + "/A.BIN");
                entries.Add(entry); f.Matches[entry.Path] = new(entry, path, "", false, "Joliet collision alias -> DIC primary ISO9660 record + exact unique size", sourceName + "/A.bin");
            }
            var hash = await new HashCalculationService().CalculateAsync(targetPath, new());
            f.Baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
            f.Inspection = new(f.Image, log, SkeletonImageKind.Raw2352, 2352, 0, 96, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main])
            { ExpectedImageCrc32 = hash.Hashes["CRC32"], ExpectedImageMd5 = hash.Hashes["MD5"], ExpectedImageSha1 = hash.Hashes["SHA-1"] };
            return f;
        }
        private static void SeparateNamespaces(byte[][] pages)
        {
            var relocated = new Dictionary<uint, uint> { [29] = 39, [32] = 42, [34] = 44 };
            foreach (var pair in relocated) { pages[pair.Value] = pages[pair.Key].ToArray(); pages[pair.Key].AsSpan().Clear(); }
            foreach (uint lba in relocated.Values)
                for (int at = 0; at + 34 <= 2048 && pages[lba][at] >= 34; at += pages[lba][at])
                {
                    uint extent = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pages[lba].AsSpan(at + 2));
                    if ((pages[lba][at + 25] & 2) != 0 && relocated.TryGetValue(extent, out uint next))
                    { System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pages[lba].AsSpan(at + 2), next); System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pages[lba].AsSpan(at + 6), next); }
                }
            foreach (var (lba, big) in new[] { (24, false), (26, true) })
                for (int at = 0; at + 8 < 2048 && pages[lba][at] != 0; at += 8 + pages[lba][at] + (pages[lba][at] & 1))
                {
                    uint extent = big ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(pages[lba].AsSpan(at + 2)) : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pages[lba].AsSpan(at + 2));
                    if (relocated.TryGetValue(extent, out uint next))
                    { if (big) System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pages[lba].AsSpan(at + 2), next); else System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pages[lba].AsSpan(at + 2), next); }
                }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pages[18].AsSpan(158), 39);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pages[18].AsSpan(162), 39);
        }
        private static void FoldPages(byte[][] pages, bool target)
        {
            var nodes = target ? new[] { ("", 29u), ("white_black", 32u), ("White_maroon", 34u) }
                : new[] { ("", 29u), ("White_maroon", 32u), ("white_black", 34u) };
            if (target)
            {
                (pages[32], pages[34]) = (pages[34], pages[32]);
                foreach (uint lba in new[] { 32u, 34u })
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pages[lba].AsSpan(2), lba);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pages[lba].AsSpan(6), lba);
                }
            }
            foreach (var (page, big) in new[] { (24, false), (26, true) })
            {
                pages[page].AsSpan().Clear(); int at = 0;
                foreach (var (name, extent) in nodes)
                {
                    byte[] bytes = name.Length == 0 ? [0] : Encoding.BigEndianUnicode.GetBytes(name); pages[page][at] = (byte)bytes.Length;
                    if (big) { System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pages[page].AsSpan(at + 2), extent); System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(pages[page].AsSpan(at + 6), 1); }
                    else { System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pages[page].AsSpan(at + 2), extent); System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(pages[page].AsSpan(at + 6), 1); }
                    bytes.CopyTo(pages[page], at + 8); at += 8 + bytes.Length + (bytes.Length & 1);
                }
            }
            pages[29].AsSpan(68).Clear(); int next = 68;
            foreach (var (name, extent) in nodes.Skip(1)) next += DicJolietPrimaryExtentTests.Record(pages[29].AsSpan(next), extent, 2048, true, Encoding.BigEndianUnicode.GetBytes(name));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private sealed class Sink(List<string> lines) : IProgress<string> { public void Report(string value) => lines.Add(value); }
    private sealed class Callback(Action<string> action) : IProgress<string> { public void Report(string value) => action(value); }
}
