using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicWriterNamespaceRecoveryTests
{
    [Theory][InlineData(1, false)][InlineData(2, false)][InlineData(1, true)]
    public async Task WinIsoMayRestoreSourceBackedEmptyDirectoriesButCannotInventFileAssignments(int mode, bool extraFile)
    {
        using var f = await Fixture.CreateAncestry(mode, winIso: true, missingEmpty: true);
        if (extraFile) File.WriteAllText(Path.Combine(f.Sources, "empty", "unmapped.bin"), "unmapped");
        var messages = new List<string>();
        bool accepted = await new DicWriterNamespaceRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches,
            f.Sources, f.Current, f.Baseline, new Callback(messages.Add)) is not null;
        Assert.True(accepted == !extraFile, string.Join(" | ", messages));
        Assert.Equal(accepted ? f.Target : f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.writer-namespace-candidate"));
    }

    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")][InlineData(1, "shared")]
    [InlineData(1, "fingerprint")][InlineData(2, "native")][InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "source")][InlineData(2, "capture")]
    public async Task WinIsoSingleTableRecoveryRequiresTheCompleteNativeFingerprint(int mode, string fault)
    {
        using var f = await Fixture.CreateAncestry(mode, winIso: true); var i = f.Inspection;
        if (fault == "fingerprint")
        {
            string path = i.CompanionPaths![0]; string text = File.ReadAllText(path);
            // Remove the native duplicate primary Type-L pointer, keeping the
            // visible source namespace and candidate target otherwise identical.
            Assert.Contains("0090 : 14 00 00 00", text);
            text = text.Replace("0090 : 14 00 00 00", "0090 : 00 00 00 00"); File.WriteAllText(path, text);
        }
        if (fault == "native") i = i with { CompanionPaths = [] };
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "source") File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]);
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 40 } };
        bool accepted = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 2, 0, f.Before.Length), f.Matches, f.Sources, f.Current, false, f.Baseline) == true
            : await new DicWriterNamespaceRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, f.Current, f.Baseline) is not null;
        Assert.Equal(fault is "direct" or "shared", accepted);
        Assert.Equal(accepted ? f.Target : f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.writer-namespace-candidate"));
    }

    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")][InlineData(1, "shared")]
    [InlineData(1, "md5")][InlineData(2, "sha1")][InlineData(1, "source")][InlineData(2, "capture")]
    public async Task MagicIsoRepairsDirectoryAncestryTogetherWithFoldedTablesAndRootConvention(int mode, string fault)
    {
        using var f = await Fixture.CreateAncestry(mode); var i = f.Inspection;
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "source") File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]);
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
        var messages = new List<string>(); var progress = new Callback(messages.Add);
        bool accepted = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 2, 0, f.Before.Length), f.Matches, f.Sources, f.Current, false, f.Baseline, progress) == true
            : await new DicWriterNamespaceRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress) is not null;
        Assert.True(accepted == (fault is "direct" or "shared"), string.Join(" | ", messages));
        Assert.Equal(accepted ? f.Target : f.Before, File.ReadAllBytes(f.Image));
        if (accepted) Assert.Contains(messages, s => s.Contains("source-paired namespace with folded path tables"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.writer-namespace-candidate"));
    }

    [Theory]
    [InlineData(1, false, "direct")][InlineData(2, false, "direct")]
    [InlineData(1, true, "direct")][InlineData(2, true, "direct")]
    [InlineData(1, false, "shared")][InlineData(2, true, "shared")]
    [InlineData(1, true, "crc")][InlineData(2, true, "md5")][InlineData(1, true, "sha1")]
    [InlineData(1, false, "capture")][InlineData(2, true, "unknown-native")]
    [InlineData(1, true, "missing")][InlineData(2, false, "source")]
    [InlineData(1, true, "extra")][InlineData(2, true, "no-strong")]
    [InlineData(1, false, "redumper")][InlineData(2, true, "size")]
    [InlineData(1, true, "framing")][InlineData(2, true, "partial-table")]
    [InlineData(1, true, "partial-writer")][InlineData(2, false, "source-name")]
    public async Task WriterPolicyRequiresClosedSourcesProtectedMetadataAndEveryHash(int mode, bool magic, string fault)
    {
        using var f = await Fixture.Create(mode, magic); var i = f.Inspection;
        if (fault == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
        if (fault == "unknown-native") i = i with { CompanionPaths = [] };
        if (fault == "missing") f.Matches.Remove(f.Matches.Keys.First());
        if (fault == "source") File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]);
        if (fault == "extra") File.WriteAllText(Path.Combine(f.Sources, "unrelated.bin"), "extra");
        if (fault == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "redumper") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        if (fault == "size") i = i with { SectorCount = i.SectorCount + 1 };
        if (fault == "framing") i = i with { NoEdcLbas = new HashSet<long> { 29 } };
        if (fault == "source-name") { string key = f.Matches.Keys.First(); f.Matches[key] = f.Matches[key] with { SourceRelativePath = "unrelated.bin" }; }
        if (fault == "partial-writer") { string path = i.CompanionPaths![0]; File.WriteAllText(path,
            System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"(?m)^01D0[^\r\n]*\r?\n", "")); }
        if (fault == "partial-table") { var text = new StringBuilder(); int user = mode == 1 ? 16 : 24;
            DicJolietPrimaryExtentTests.Dump(text, 24, f.Before.AsSpan(24 * 2352 + user, 2048).ToArray()); File.AppendAllText(i.CompanionPaths![0], text.ToString()); }
        var messages = new List<string>(); var progress = new Callback(messages.Add);
        bool accepted = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 2, 0, f.Before.Length), f.Matches, f.Sources, f.Current, false, f.Baseline, progress) == true
            : await new DicWriterNamespaceRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress) is not null;
        Assert.True(accepted == (fault is "direct" or "shared"), string.Join(" | ", messages));
        Assert.Equal(accepted ? f.Target : f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.writer-namespace-candidate"));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task SourceChangeAndCancellationDoNotReplaceTheBaseline(bool cancel)
    {
        using var f = await Fixture.Create(1, true); using var stop = new CancellationTokenSource(); bool reached = false;
        var progress = new Callback(s => { if (!s.StartsWith("DIC WRITER NAMESPACE:")) return; reached = true;
            if (cancel) stop.Cancel(); else File.WriteAllBytes(f.Matches.Values.First().SourcePath, new byte[4]); });
        var task = new DicWriterNamespaceRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); else Assert.Null(await task);
        Assert.True(reached); Assert.Equal(f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.writer-namespace-candidate"));
    }

    [Fact]
    public async Task ChangedNativeCaptureCannotPromoteACompletedCandidate()
    {
        using var f = await Fixture.Create(1, true); bool reached = false;
        var progress = new Callback(s => { if (!s.StartsWith("DIC WRITER NAMESPACE:")) return; reached = true;
            // Change an existing valid captured descriptor. An unrelated
            // payload-only hexdump outside metadata is not native fill evidence.
            string path = f.Inspection.CompanionPaths![0], text = File.ReadAllText(path);
            const string oldRow = "0050 : 60 00 00 00 00 00 00 60";
            Assert.Contains(oldRow, text);
            File.WriteAllText(path, text.Replace(oldRow, "0050 : 61 00 00 00 00 00 00 61")); });
        Assert.Null(await new DicWriterNamespaceRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress));
        Assert.True(reached); Assert.Equal(f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.writer-namespace-candidate"));
    }

    [Theory]
    [InlineData("CD Wizard (c) VoB 1997", true)]
    [InlineData("CD Wizard (c) VoB 1998", false)]
    [InlineData("Publisher CD Wizard (c) VoB 1997", false)]
    [InlineData("MagicISO v5.00 COPYRIGHT (C) 2001-2004 MagicISO, Inc.", true)]
    [InlineData("MagicISO v5.01 COPYRIGHT (C) 2001-2004 MagicISO, Inc.", false)]
    [InlineData("MagicISO v5.000 COPYRIGHT (C) 2001-2004 MagicISO, Inc.", false)]
    [InlineData("WinISO software", true)]
    [InlineData("", false)]
    public void OnlyObservedWriterVersionsSelectTheCandidate(string preparer, bool expected)
        => Assert.Equal(expected, DicWriterNamespaceRecoveryService.SelectPolicy(new("", "", preparer)) is not null);

    private sealed class Fixture : IDisposable
    {
        internal string Root = Path.Combine(Path.GetTempPath(), "writer-namespace-" + Guid.NewGuid().ToString("N"));
        internal string Image = "", Sources = ""; internal byte[] Before = [], Target = [];
        internal SkeletonInspectionResult Inspection = null!; internal HashCalculationResult Baseline = null!;
        internal Dictionary<string, SkeletonSourceMatch> Matches = [];
        internal DicJolietNameUpdateResult Current = new(true, 2, 0, 2, "known ordinary sources", [])
        { RecordOrdering = JolietRecordOrdering.CaseSensitiveUcs2Identifier, PathTableOrdering = JolietPathTableOrdering.CaseSensitiveUcs2Identifier };

        internal static async Task<Fixture> Create(int mode, bool magic)
        {
            var f = new Fixture(); Directory.CreateDirectory(f.Root); f.Sources = Path.Combine(f.Root, "sources"); Directory.CreateDirectory(f.Sources);
            f.Image = Path.Combine(f.Root, "baseline.bin"); var pages = DicJolietPrimaryExtentTests.Pages(false, marker: false);
            string writer = magic ? "MagicISO v5.00 COPYRIGHT (C) 2001-2004 MagicISO, Inc." : "CD Wizard (c) VoB 1997";
            pages[16].AsSpan(446, 128).Fill(32); Encoding.ASCII.GetBytes(writer).CopyTo(pages[16], 446);
            foreach (var (lba, big, extent) in new[] { (20, false, 28u), (22, true, 28u), (24, false, 29u), (26, true, 29u) })
            {
                pages[lba].AsSpan().Clear(); pages[lba][0] = 1;
                if (big) { BinaryPrimitives.WriteUInt32BigEndian(pages[lba].AsSpan(2), extent); BinaryPrimitives.WriteUInt16BigEndian(pages[lba].AsSpan(6), 1); }
                else { BinaryPrimitives.WriteUInt32LittleEndian(pages[lba].AsSpan(2), extent); BinaryPrimitives.WriteUInt16LittleEndian(pages[lba].AsSpan(6), 1); }
            }
            foreach (int at in new[] { 16, 17 }) { BinaryPrimitives.WriteUInt32LittleEndian(pages[at].AsSpan(132), 10); BinaryPrimitives.WriteUInt32BigEndian(pages[at].AsSpan(136), 10); }
            string[] source = magic ? ["Z.bin", "A.bin"] : ["INSTALL.EXE", "INST_DOS.EXE"];
            uint[] extents = magic ? [51, 50] : [50, 51]; int[] lengths = magic ? [5, 4] : [4, 5];
            foreach (int lba in new[] { 28, 29 })
            {
                pages[lba].AsSpan().Clear(); int at = DicJolietPrimaryExtentTests.Record(pages[lba], (uint)lba, 2048, true, [0]);
                at += DicJolietPrimaryExtentTests.Record(pages[lba].AsSpan(at), (uint)lba, 2048, true, [1]);
                var order = lba == 28 || !magic ? new[] { 0, 1 } : new[] { 1, 0 };
                foreach (int index in order)
                {
                    byte[] name = lba == 28 ? Encoding.ASCII.GetBytes(source[index].ToUpperInvariant() + ";1") : Encoding.BigEndianUnicode.GetBytes(source[index]);
                    at += DicJolietPrimaryExtentTests.Record(pages[lba].AsSpan(at), extents[index], (uint)lengths[index], false, name);
                }
            }
            var target = pages.Select(p => p.ToArray()).ToArray(); target[29].AsSpan(68).Clear(); int next = 68;
            foreach (int index in magic ? new[] { 0, 1 } : new[] { 1, 0 })
                next += DicJolietPrimaryExtentTests.Record(target[29].AsSpan(next), extents[index], (uint)lengths[index], false, Encoding.BigEndianUnicode.GetBytes(source[index]));
            if (magic) foreach (int lba in new[] { 24, 26 }) target[lba][0] = 2;
            string main = Path.Combine(f.Root, "disc_mainInfo.txt"), log = Path.Combine(f.Root, "disc_volDesc.txt");
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n"); foreach (int lba in new[] { 16, 17, 20, 22, 28 }) DicJolietPrimaryExtentTests.Dump(text, lba, pages[lba]);
            File.WriteAllText(main, text.ToString()); File.WriteAllText(log, "");
            var entries = new List<SkeletonContentEntry>();
            for (int n = 0; n < source.Length; n++)
            {
                string path = Path.Combine(f.Sources, source[n]); File.WriteAllBytes(path, pages[extents[n]][..lengths[n]]); File.SetLastWriteTimeUtc(path, new DateTime(1998, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                string native = "/" + source[n].ToUpperInvariant(); var entry = new SkeletonContentEntry(native, extents[n], lengths[n], null, null, RequiresSource: true,
                    RecordingTime: new DateTimeOffset(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: native);
                entries.Add(entry); f.Matches[native] = new(entry, path, "", false, "Joliet tree path (primary-compatible spelling) + exact size", source[n]);
            }
            f.Before = DicJolietPrimaryExtentTests.Raw(pages, mode); f.Target = DicJolietPrimaryExtentTests.Raw(target, mode);
            File.WriteAllBytes(f.Image, f.Target); var expected = await new HashCalculationService().CalculateAsync(f.Image, new());
            File.WriteAllBytes(f.Image, f.Before); f.Baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
            f.Inspection = new(f.Image, log, SkeletonImageKind.Raw2352, 2352, 0, pages.Length, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main])
            { ExpectedImageCrc32 = expected.Hashes["CRC32"], ExpectedImageMd5 = expected.Hashes["MD5"], ExpectedImageSha1 = expected.Hashes["SHA-1"] };
            return f;
        }
        internal static async Task<Fixture> CreateAncestry(int mode, bool winIso = false, bool missingEmpty = false)
        {
            var f = await Create(mode, true);
            foreach (var match in f.Matches.Values) File.Delete(match.SourcePath);
            f.Matches.Clear(); var pages = DicJolietPrimaryExtentTests.Pages(false, marker: false);
            Encoding.ASCII.GetBytes(winIso ? "WinISO software" : "MagicISO v5.00 COPYRIGHT (C) 2001-2004 MagicISO, Inc.").CopyTo(pages[16], 446);
            if (winIso) { BinaryPrimitives.WriteUInt32LittleEndian(pages[16].AsSpan(144), 20); pages[17].AsSpan(148, 4).Clear(); "%/E"u8.CopyTo(pages[17].AsSpan(88)); }
            void Both(byte[] bytes, int at, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value); BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at + 4), value); }
            Both(pages[16], 132, missingEmpty ? 52u : 38u); Both(pages[17], 132, missingEmpty ? 64u : 46u); if (winIso) Both(pages[17], 158, 40);
            int root = winIso ? 40 : 29; int Child(int n) => winIso ? 41 + n + (missingEmpty && n == 1 ? 1 : 0) : 31 + 2 * n;
            void Table(byte[] page, bool big, uint root, (string Name, uint Extent)[] dirs, bool wide, bool rootTwo = false)
            {
                page.AsSpan().Clear(); int at = 0;
                void Add(byte[] name, uint extent) { page[at] = (byte)name.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(at + 2), extent); BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(at + 6), 1); }
                    else { BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(at + 2), extent); BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(at + 6), 1); } name.CopyTo(page, at + 8); at += 8 + name.Length + (name.Length & 1); }
                Add(rootTwo ? [0, 0] : [0], root); foreach (var d in dirs) Add(wide ? Encoding.BigEndianUnicode.GetBytes(d.Name) : Encoding.ASCII.GetBytes(d.Name), d.Extent);
            }
            void DirectoryPage(byte[] page, uint self, uint parent, params (string Name, uint Extent, uint Size, bool Directory, bool Wide)[] rows)
            {
                page.AsSpan().Clear(); int at = DicJolietPrimaryExtentTests.Record(page, self, 2048, true, [0]);
                at += DicJolietPrimaryExtentTests.Record(page.AsSpan(at), parent, 2048, true, [1]);
                foreach (var row in rows) at += DicJolietPrimaryExtentTests.Record(page.AsSpan(at), row.Extent, row.Size, row.Directory,
                    row.Wide ? Encoding.BigEndianUnicode.GetBytes(row.Name) : Encoding.ASCII.GetBytes(row.Name));
            }
            foreach (var pair in new[] { (20, false), (22, true) }) Table(pages[pair.Item1], pair.Item2, 28, [("BIN", 30), ("SUPPORT", 32)], false);
            foreach (var pair in new[] { (24, false), (26, true) }) Table(pages[pair.Item1], pair.Item2, (uint)root, [("Support", (uint)Child(0)), ("bin", (uint)Child(1))], true);
            DirectoryPage(pages[28], 28, 28, ("BIN", 30, 2048, true, false), ("SUPPORT", 32, 2048, true, false));
            if (missingEmpty)
            {
                foreach (var pair in new[] { (20, false), (22, true) }) Table(pages[pair.Item1], pair.Item2, 28, [("BIN", 30), ("EMPTY", 34), ("SUPPORT", 32)], false);
                DirectoryPage(pages[28], 28, 28, ("BIN", 30, 2048, true, false), ("EMPTY", 34, 2048, true, false), ("SUPPORT", 32, 2048, true, false));
                DirectoryPage(pages[34], 34, 28); Directory.CreateDirectory(Path.Combine(f.Sources, "empty"));
                Directory.SetLastWriteTimeUtc(Path.Combine(f.Sources, "empty"), new DateTime(1998, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            }
            DirectoryPage(pages[root], (uint)root, (uint)root, ("Support", (uint)Child(0), 2048, true, true), ("bin", (uint)Child(1), 2048, true, true));
            var entries = new List<SkeletonContentEntry>();
            for (int n = 0; n < 2; n++)
            {
                uint extent = (uint)(50 + n), length = (uint)(4 + n); string dir = n == 0 ? "bin" : "Support";
                DirectoryPage(pages[Child(n)], (uint)Child(n), (uint)root, ("Payload.bin", extent, length, false, true));
                DirectoryPage(pages[30 + 2 * n], (uint)(30 + 2 * n), 28, ("PAYLOAD.BIN;1", extent, length, false, false));
                pages[extent].AsSpan(0, (int)length).Fill((byte)(n + 1)); string relative = dir + "/Payload.bin", native = "/" + dir.ToUpperInvariant() + "/PAYLOAD.BIN";
                Directory.CreateDirectory(Path.Combine(f.Sources, dir)); string path = Path.Combine(f.Sources, dir, "Payload.bin"); File.WriteAllBytes(path, pages[extent][..(int)length]);
                File.SetLastWriteTimeUtc(path, new DateTime(1998, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                var entry = new SkeletonContentEntry(native, extent, length, null, null, RequiresSource: true, RecordingTime: new DateTimeOffset(1998, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: native);
                entries.Add(entry); f.Matches[native] = new(entry, path, "", false, "Joliet tree path (primary-compatible spelling) + exact size", relative);
            }
            var target = pages.Select(p => p.ToArray()).ToArray();
            DirectoryPage(target[root], (uint)root, (uint)root, ("bin", (uint)Child(0), 2048, true, true), ("Support", (uint)Child(1), 2048, true, true));
            foreach (var pair in new[] { (24, false), (26, true) })
                if (!winIso || pair.Item1 == 24) Table(target[pair.Item1], pair.Item2, (uint)root, [("bin", (uint)Child(0)), ("Support", (uint)Child(1))], true, true);
            if (missingEmpty)
            {
                DirectoryPage(target[root], (uint)root, (uint)root, ("bin", 41, 2048, true, true), ("empty", 42, 2048, true, true), ("Support", 43, 2048, true, true));
                DirectoryPage(target[42], 42, (uint)root); Table(target[24], false, (uint)root, [("bin", 41), ("empty", 42), ("Support", 43)], true, true);
            }
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int lba in new[] { 16, 17, 20, 22, 28, 30, 32 }) DicJolietPrimaryExtentTests.Dump(text, lba, pages[lba]);
            if (missingEmpty) DicJolietPrimaryExtentTests.Dump(text, 34, pages[34]);
            File.WriteAllText(f.Inspection.CompanionPaths![0], text.ToString());
            if (missingEmpty)
            {
                var nativeLog = new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 96\nPath Table Size: 52\nLocation of Occurrence of Path Table: 20\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
                foreach (var row in new[] { ("\0", 28), ("BIN", 30), ("EMPTY", 34), ("SUPPORT", 32) })
                    nativeLog.Append($"Length of Directory Identifier: {row.Item1.Length}\nLength of Extended Attribute Record: 0\nPosition of Extent: {row.Item2}\nNumber of Upper Directory: 1\nDirectory Identifier: {row.Item1}\n\n");
                File.WriteAllText(Path.Combine(f.Root, "disc_volDesc.txt"), nativeLog.ToString());
            }
            f.Before = DicJolietPrimaryExtentTests.Raw(pages, mode); f.Target = DicJolietPrimaryExtentTests.Raw(target, mode);
            File.WriteAllBytes(f.Image, f.Target); var expected = await new HashCalculationService().CalculateAsync(f.Image, new());
            File.WriteAllBytes(f.Image, f.Before); f.Baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
            f.Inspection = f.Inspection with { Entries = entries, ExpectedImageCrc32 = expected.Hashes["CRC32"], ExpectedImageMd5 = expected.Hashes["MD5"], ExpectedImageSha1 = expected.Hashes["SHA-1"] };
            return f;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private sealed class Callback(Action<string> action) : IProgress<string> { public void Report(string value) => action(value); }
}
