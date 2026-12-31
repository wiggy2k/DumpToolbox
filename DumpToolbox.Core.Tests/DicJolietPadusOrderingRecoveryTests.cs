using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietPadusOrderingRecoveryTests
{
    [Theory]
    [InlineData(1, null)] [InlineData(2, null)]
    [InlineData(1, "md5")] [InlineData(2, "sha1")]
    [InlineData(1, "crc")] [InlineData(2, "missing-hash")]
    [InlineData(1, "family")] [InlineData(2, "version")]
    [InlineData(1, "log-marker")] [InlineData(2, "native-version")]
    [InlineData(1, "missing-source")] [InlineData(2, "extra-source")]
    [InlineData(1, "missing-empty-folder")] [InlineData(2, "source-time")]
    [InlineData(1, "capture")] [InlineData(2, "zero")]
    [InlineData(1, "fill")] [InlineData(2, "qfault")]
    [InlineData(1, "partial-known")] [InlineData(2, "padding")]
    [InlineData(1, "table-log")] [InlineData(2, "second-table")]
    [InlineData(1, "live-overlap")] [InlineData(2, "wrong-current-pt")]
    [InlineData(1, "source-relative")] [InlineData(2, "mutate-name")]
    [InlineData(1, "header")] [InlineData(2, "xa")]
    [InlineData(1, "body-budget")] [InlineData(2, "source-spelling")]
    public async Task OnePackedCp932DepthFirstCandidateRequiresEveryTargetAndGuard(int mode, string? obstacle)
    {
        using var f = new Fixture(mode); await f.Prepare();
        var inspection = f.Inspection; var current = f.Current;
        if (obstacle is null) f.AssertTargetNeedsBothCp932AndDfs();
        if (obstacle == "md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
        if (obstacle == "sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
        if (obstacle == "crc") inspection = inspection with { ExpectedImageCrc32 = "00000000" };
        if (obstacle == "missing-hash") inspection = inspection with { ExpectedImageMd5 = null };
        if (obstacle == "family") f.ReplaceMarker("Other writer 5.00.07.1180");
        if (obstacle == "version") f.ReplaceMarker("Padus PFC test 5.00.07.1181");
        if (obstacle == "log-marker") File.AppendAllText(f.VolumeLog, "\n========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nApplication Identifier: different\n", Encoding.Latin1);
        if (obstacle == "native-version") f.MutateNativeFileVersion();
        if (obstacle == "missing-source") File.Delete(f.SourceFile("A/安.txt"));
        if (obstacle == "extra-source") File.WriteAllBytes(Path.Combine(f.Source, "extra.bin"), [1]);
        if (obstacle == "missing-empty-folder") Directory.Delete(Path.Combine(f.Source, "A", "Nest", "Empty"));
        if (obstacle == "source-time") File.SetLastWriteTimeUtc(f.SourceFile("A/安.txt"), f.Time.UtcDateTime.AddSeconds(1));
        if (obstacle == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 32 } };
        if (obstacle == "zero") inspection = inspection with { DicExactZeroSectorLbas = new HashSet<long> { 32 } };
        if (obstacle == "fill") inspection = inspection with { DicFill55ExceptHeaderLbas = new HashSet<long> { 32 } };
        if (obstacle == "qfault") inspection = inspection with { DicMode2Form1QFaultLbas = new HashSet<long> { 32 } };
        if (obstacle == "partial-known") f.CapturePartialMetadata(32);
        if (obstacle == "padding") f.MutatePayload(31, p => p[^1] = 7);
        if (obstacle == "table-log") File.WriteAllText(f.VolumeLog, File.ReadAllText(f.VolumeLog, Encoding.Latin1).Replace("Position of Extent: 21\n", "Position of Extent: 99\n", StringComparison.Ordinal), Encoding.Latin1);
        if (obstacle == "second-table") f.MutatePayload(36, p => p[2] ^= 1);
        if (obstacle == "live-overlap") inspection = inspection with { Entries = inspection.Entries.Append(new SkeletonContentEntry("/extra-live", 32, 2, null, null, RequiresSource: false)).ToArray() };
        if (obstacle == "wrong-current-pt") current = current with { PathTableOrdering = JolietPathTableOrdering.ShiftJisByteOrder };
        if (obstacle == "source-relative") { string key = f.Matches.Keys.First(); f.Matches[key] = f.Matches[key] with { SourceRelativePath = "wrong/file.txt" }; }
        if (obstacle == "source-spelling") { string key = f.Matches.Keys.First(k => f.Matches[k].SourceRelativePath!.EndsWith(".txt", StringComparison.Ordinal)); f.Matches[key] = f.Matches[key] with { SourceRelativePath = f.Matches[key].SourceRelativePath!.Replace(".txt", ".TXT", StringComparison.Ordinal) }; }
        if (obstacle == "header") f.MutateFrame(32, bytes => bytes[12] ^= 1);
        if (obstacle == "xa") f.MutateFrame(32, bytes => bytes[16] ^= 1);
        if (obstacle == "body-budget") f.MutatePayload(30, p => Both(p.AsSpan(10), 4097 * 2048));
        byte[] original = File.ReadAllBytes(f.Image); bool nameChanged = false; var messages = new List<string>();
        var progress = new Inline(s =>
        {
            messages.Add(s);
            if (obstacle == "mutate-name" && s.Contains("support one packed"))
            { File.Move(f.SourceFile("A/安.txt"), f.SourceFile("A/安2.txt")); nameChanged = true; }
        });
        var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var result = await new DicJolietPadusOrderingRecoveryService().TryRecoverAsync(inspection, f.Image, f.Matches, f.Source, current, baseline, progress);
        if (obstacle is null)
        {
            Assert.True(result is not null, string.Join(" | ", messages) + " | " + await f.Diagnose());
            Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
            Assert.Contains(messages, s => s.Contains("actual size/CRC32/MD5/SHA1 match"));
        }
        else { Assert.Null(result); Assert.Equal(original, File.ReadAllBytes(f.Image)); }
        if (obstacle == "mutate-name") Assert.True(nameChanged);
        Assert.Empty(Directory.GetFiles(f.Root, "*.padus-order-candidate"));
    }

    [Theory]
    [InlineData("安.txt", "愛.txt", true)]
    [InlineData("あ.txt", "ア.txt", false)]
    [InlineData("A.txt", "B.txt", false)]
    [InlineData("安.txt", "😀.txt", false)]
    [InlineData("安.txt", "¥.txt", false)]
    public void SourceOrderEvidenceRequiresLosslessRoundtripAndAnActualInversion(string a, string b, bool expected)
    {
        Assert.Equal(expected, DicJolietPadusOrderingRecoveryService.HasLosslessCp932Inversion(["A/" + a, "A/" + b], ["", "A"]));
        Assert.False(DicJolietPadusOrderingRecoveryService.HasLosslessCp932Inversion(["親/" + a, "親/" + b], ["", "親"]));
    }

    [Fact]
    public async Task CancellationRetainsBaselineAndReleasesCandidate()
    {
        using var f = new Fixture(2); await f.Prepare(); var bytes = File.ReadAllBytes(f.Image); using var stop = new CancellationTokenSource();
        var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicJolietPadusOrderingRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Source, f.Current, baseline,
            new Inline(s => { if (s.Contains("support one packed")) stop.Cancel(); }), stop.Token));
        Assert.Equal(bytes, File.ReadAllBytes(f.Image)); Assert.Empty(Directory.GetFiles(f.Root, "*.padus-order-candidate"));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task RootAndAncestorLinksDeclineWithAnOtherwiseValidTarget(bool ancestor)
    {
        using var f = new Fixture(1); await f.Prepare(); string link = f.Root + "-link";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
                var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", "New-Item -ItemType Junction -Path " + Quote(link) + " -Target " + Quote(ancestor ? f.Root : f.Source) + " | Out-Null" }) start.ArgumentList.Add(a);
                using var process = System.Diagnostics.Process.Start(start)!; var error = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync(); Assert.True(process.ExitCode == 0, await error);
            }
            else Directory.CreateSymbolicLink(link, ancestor ? f.Root : f.Source);
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            byte[] original = File.ReadAllBytes(f.Image); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
            Assert.Null(await new DicJolietPadusOrderingRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, ancestor ? Path.Combine(link, "files") : link, f.Current, baseline));
            Assert.Equal(original, File.ReadAllBytes(f.Image));
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }
    }

    [Theory] [InlineData(1)] [InlineData(2)]
    public async Task SharedPublicRecoveryUsesTheSameSingleCandidate(int mode)
    {
        using var f = new Fixture(mode); await f.Prepare(); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new()); var messages = new List<string>();
        bool? result = await new DicRebuildRecoveryService().TryRecoverAsync(f.Inspection, new(f.Image, f.Matches.Count, 0, baseline.FileLength), f.Matches, f.Source, f.Current, false, baseline, new Inline(messages.Add));
        Assert.True(result, string.Join(" | ", messages)); Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
        Assert.Contains(messages, s => s.Contains("JOLIET PADUS DFS:") && s.Contains("actual size/CRC32/MD5/SHA1 match"));
    }

    [Theory] [InlineData("name")] [InlineData("version")] [InlineData("size")] [InlineData("time")] [InlineData("system-use")]
    public void RecordIdentityAllowsDirectoryExtentRelocationAndNothingElse(string fault)
    {
        var directory = new byte[64]; int count = Record(directory, 30, 2048, true, Encoding.BigEndianUnicode.GetBytes("Child")); directory = directory[..count];
        var relocated = directory.ToArray(); Both(relocated.AsSpan(2), 31);
        Assert.Equal(DicJolietPadusOrderingRecoveryService.NormalizeRecord(directory), DicJolietPadusOrderingRecoveryService.NormalizeRecord(relocated));
        var file = new byte[64]; count = Record(file, 80, 4, false, Encoding.BigEndianUnicode.GetBytes("安.txt;1")); file = file[..(count + 2)]; file[0] += 2; file[^1] = 9;
        var changed = file.ToArray(); switch (fault) { case "name": changed[34] ^= 1; break; case "version": changed[33 + changed[32] - 1] = 50; break; case "size": Both(changed.AsSpan(10), 5); break; case "time": changed[18]++; break; case "system-use": changed[^1] ^= 1; break; }
        Assert.NotEqual(DicJolietPadusOrderingRecoveryService.NormalizeRecord(file), DicJolietPadusOrderingRecoveryService.NormalizeRecord(changed));
    }

    internal sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dic-padus-fixture-" + Guid.NewGuid().ToString("N"));
        public string Source => Path.Combine(Root, "files"); public string Image => Path.Combine(Root, "baseline.bin"); public string Target => Path.Combine(Root, "target.bin");
        public string VolumeLog => Path.Combine(Root, "disc_volDesc.txt"); private string Main => Path.Combine(Root, "disc_mainInfo.txt");
        public DateTimeOffset Time { get; } = new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public DicJolietNameUpdateResult Current { get; private set; } = null!;
        public Dictionary<string, SkeletonSourceMatch> Matches { get; } = new(StringComparer.OrdinalIgnoreCase);
        private readonly int mode;
        private readonly bool cp932Aliases;
        private readonly (string Primary, string Source, ushort Parent)[] dirs = [("", "", 1), ("A", "A", 1), ("B", "B", 1), ("A/NEST", "A/Nest", 2), ("A/NEST/EMPTY", "A/Nest/Empty", 4)];
        private readonly (string Relative, uint Lba, byte[] Data)[] files = [("A/安.txt", 80, [1, 2, 3]), ("A/愛.txt", 81, [4, 5, 6, 7]), ("B/b.bin", 82, [8]), ("A/Nest/c.bin", 83, [9, 10]), ("Root.bin", 84, [11]), ("A/Nest/予.txt", 85, [12, 13, 14])];
        private byte[][] native = null!;
        public string SourceFile(string path) => Path.Combine(Source, path.Replace('/', Path.DirectorySeparatorChar));
        public Fixture(int mode, bool cp932Aliases = false)
        {
            this.mode = mode; this.cp932Aliases = cp932Aliases;
            // This second formatter fixture uses unambiguous raw CP932 aliases.
            // The existing fixture retains its separate trail-byte scenario.
            if (cp932Aliases) files = files.Where(f => !f.Relative.Contains("予", StringComparison.Ordinal)).ToArray();
            Directory.CreateDirectory(Source); foreach (var d in dirs.Skip(1)) Directory.CreateDirectory(SourceFile(d.Source));
        }
        public async Task Prepare()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); var cp = Encoding.GetEncoding(932);
            native = Enumerable.Range(0, 140).Select(_ => new byte[2048]).ToArray();
            uint primarySize = Table(native[25], dirs.Select((d, n) => (d.Primary, (uint)(20 + n), d.Parent)).ToArray(), false, false);
            Table(native[26], dirs.Select((d, n) => (d.Primary, (uint)(20 + n), d.Parent)).ToArray(), true, false);
            var dfs = new Dictionary<string, uint>(StringComparer.Ordinal) { [""] = 30, ["A"] = 31, ["B"] = 34, ["A/Nest"] = 32, ["A/Nest/Empty"] = 33 };
            uint secondarySize = Table(native[35], dirs.Select(d => (d.Source, dfs[d.Source], d.Parent)).ToArray(), false, true); native[35].AsSpan().Clear();
            foreach (int lba in new[] { 16, 17 })
            {
                var p = native[lba]; p[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1; Both(p.AsSpan(80), 140); Both(p.AsSpan(132), lba == 16 ? primarySize : secondarySize);
                p[120] = p[123] = p[124] = p[127] = 1; p[129] = p[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(140), (uint)(lba == 16 ? 25 : 35)); BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(148), (uint)(lba == 16 ? 26 : 36)); Record(p.AsSpan(156), (uint)(lba == 16 ? 20 : 30), 2048, true, [0]);
            }
            cp.GetBytes(cp932Aliases ? "Padus PFC バージョン 3.00.05.726" : "Padus PFC test 5.00.07.1180").CopyTo(native[16], 574); "%/E"u8.CopyTo(native[17].AsSpan(88)); native[18][0] = 255; "CD001"u8.CopyTo(native[18].AsSpan(1)); native[18][6] = 1;
            for (int n = 0; n < dirs.Length; n++)
            {
                var d = dirs[n]; int position = 0; Add(native, (uint)(20 + n), ref position, (uint)(20 + n), 2048, true, [0]); Add(native, (uint)(20 + n), ref position, (uint)(19 + d.Parent), 2048, true, [1]);
                foreach (var child in dirs.Select((v, k) => (v, k)).Where(c => c.k > 0 && c.v.Parent == n + 1)) Add(native, (uint)(20 + n), ref position, (uint)(20 + child.k), 2048, true, Encoding.ASCII.GetBytes(Leaf(child.v.Primary)));
                foreach (var file in files.Where(f => Parent(f.Relative) == d.Source))
                {
                    byte[] id = cp.GetBytes(Leaf(file.Relative).ToUpperInvariant() + ";1"); Add(native, (uint)(20 + n), ref position, file.Lba, (uint)file.Data.Length, false, id);
                    string primary = d.Primary.Length == 0 ? Encoding.Latin1.GetString(id[..^2]) : d.Primary + "/" + Encoding.Latin1.GetString(id[..^2]);
                    string source = SourceFile(file.Relative); File.WriteAllBytes(source, file.Data); File.SetLastWriteTimeUtc(source, Time.UtcDateTime);
                    // Mirror the public importer path spelling while PRIMARY
                    // ancestry remains encoded separately in its raw records.
                    bool trailByte = primary.Contains('\\'); primary = primary.Replace('\\', '/');
                    var entry = new SkeletonContentEntry("/" + primary, file.Lba, file.Data.Length, null, null, RequiresSource: true, RecordingTime: Time, IsoOriginalPath: "/" + primary);
                    Matches[entry.Path] = new(entry, source, "", false, trailByte ? "Same-directory exact size + unique DIC recording timestamp" : "Joliet path -> DIC primary ISO9660 record + exact size", file.Relative);
                }
            }
            WriteLogs(); string skeleton = Path.Combine(Root, "native.bin"); File.WriteAllBytes(skeleton, Raw(native));
            Inspection = new(skeleton, VolumeLog, SkeletonImageKind.Raw2352, 2352, 0, 140, Matches.Values.Select(m => m.Entry).ToArray(), "", Matches.Count, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [Main]);
            var importer = new DicLogImportService(); var control = await importer.PreviewMatchedJolietNamesAsync(Inspection, Matches, Source, false);
            Assert.True(control.Update.Updated, string.Join(" | ", control.Update.Warnings)); Current = control.Update;
            string named = Path.Combine(Root, "named.bin"); await importer.MaterializeJolietPreviewAsync(skeleton, named, control);
            await new SkeletonResurrectionService().ResurrectAsync(Inspection with { MaterializedSkeletonPath = named }, Matches, Image, false, deferEofRecovery: true);
            File.WriteAllBytes(Target, Raw(IndependentTarget(dfs, true)));
            var h = await new HashCalculationService().CalculateAsync(Target, new()); Inspection = Inspection with { MaterializedSkeletonPath = Image, ExpectedImageCrc32 = h.Hashes["CRC32"], ExpectedImageMd5 = h.Hashes["MD5"], ExpectedImageSha1 = h.Hashes["SHA-1"] };
        }
        private byte[][] IndependentTarget(Dictionary<string, uint> extents, bool cpOrder)
        {
            var output = native.Select(p => p.ToArray()).ToArray();
            Table(output[35], dirs.Select(d => (d.Source, extents[d.Source], d.Parent)).ToArray(), false, true); Table(output[36], dirs.Select(d => (d.Source, extents[d.Source], d.Parent)).ToArray(), true, true);
            foreach (var d in dirs)
            {
                int p = 0; uint extent = extents[d.Source]; Add(output, extent, ref p, extent, 2048, true, [0]); Add(output, extent, ref p, extents[Parent(d.Source)], 2048, true, [1]);
                var children = dirs.Where(c => c.Source.Length > 0 && Parent(c.Source) == d.Source).Select(c => (Name: Leaf(c.Source), Extent: extents[c.Source], Size: 2048u, Dir: true));
                var leaves = files.Where(f => Parent(f.Relative) == d.Source).Select(f => (Name: Leaf(f.Relative), Extent: f.Lba, Size: (uint)f.Data.Length, Dir: false));
                // Independent expected Japanese order is explicit, not obtained
                // from the production comparer or a candidate preview.
                var rows = children.Concat(leaves).OrderBy(r => cpOrder && r.Name == "愛.txt" ? "安.0" : r.Name, StringComparer.Ordinal);
                foreach (var r in rows) Add(output, extent, ref p, r.Extent, r.Size, r.Dir, Encoding.BigEndianUnicode.GetBytes(r.Name + (r.Dir ? "" : ";1")));
            }
            foreach (var file in files) file.Data.CopyTo(output[file.Lba], 0); return output;
        }
        public void AssertTargetNeedsBothCp932AndDfs()
        {
            var bfs = new Dictionary<string, uint> { [""] = 30, ["A"] = 31, ["B"] = 32, ["A/Nest"] = 33, ["A/Nest/Empty"] = 34 };
            var dfs = new Dictionary<string, uint> { [""] = 30, ["A"] = 31, ["B"] = 34, ["A/Nest"] = 32, ["A/Nest/Empty"] = 33 };
            Assert.NotEqual(File.ReadAllBytes(Target), Raw(IndependentTarget(bfs, true))); Assert.NotEqual(File.ReadAllBytes(Target), Raw(IndependentTarget(dfs, false)));
        }
        public void ReplaceMarker(string text) { native[16].AsSpan(574, 128).Clear(); Encoding.Latin1.GetBytes(text).CopyTo(native[16], 574); MutatePayload(16, p => native[16].CopyTo(p, 0)); WriteLogs(); }
        public void MutateNativeFileVersion() { native[21][^1] = 0; int p = 0; while (native[21][p] != 0) { if ((native[21][p + 25] & 2) == 0) { native[21][p + 33 + native[21][p + 32] - 1] = 50; break; } p += native[21][p]; } MutatePayload(21, b => native[21].CopyTo(b, 0)); WriteLogs(); }
        public void CapturePartialMetadata(int lba)
        {
            var raw = File.ReadAllBytes(Image).AsSpan(lba * 2352, 2352).ToArray(); CdPregapScrambleService.ScrambleSectorInPlace(raw); int prefix = (mode == 1 ? 16 : 24) + 64;
            var shifted = new byte[2352]; raw.AsSpan(0, prefix).CopyTo(shifted.AsSpan(2352 - prefix)); var text = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"); Dump(text, lba, shifted); File.AppendAllText(Main, text.ToString());
        }
        public void MutateFrame(int lba, Action<byte[]> mutate) { var bytes = File.ReadAllBytes(Image); var frame = bytes.AsSpan(lba * 2352, 2352).ToArray(); mutate(frame); frame.CopyTo(bytes, lba * 2352); File.WriteAllBytes(Image, bytes); }
        public void MutatePayload(int lba, Action<byte[]> mutate) { byte[] bytes = File.ReadAllBytes(Image); int user = mode == 1 ? 16 : 24; var p = bytes.AsSpan(lba * 2352 + user, 2048).ToArray(); mutate(p); p.CopyTo(bytes, lba * 2352 + user); SkeletonResurrectionService.RebuildForm1ProtectionFields(bytes.AsSpan(lba * 2352, 2352)); File.WriteAllBytes(Image, bytes); }
        private void WriteLogs()
        {
            var text = new StringBuilder($"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nApplication Identifier: {Encoding.Latin1.GetString(native[16], 574, 128).TrimEnd(' ', '\0')}\nVolume Space Size: 140\nPath Table Size: {BinaryPrimitives.ReadUInt32LittleEndian(native[16].AsSpan(132))}\nLocation of Occurrence of Path Table: 25\n========== LBA[000025, 0x00019]: Path Table Record ==========\n");
            foreach (var row in dirs.Select((d, n) => (d, n))) { string name = row.n == 0 ? "\0" : Leaf(row.d.Primary); text.Append($"Length of Directory Identifier: {name.Length}\nPosition of Extent: {20 + row.n}\nNumber of Upper Directory: {row.d.Parent}\nDirectory Identifier: {name}\n\n"); }
            // The supplementary application display can be abbreviated. It is
            // not a second PRIMARY identity witness and must not veto the PVD.
            text.Append("========== LBA[000017, 0x00011]: Volume Descriptor ==========\nVolume Descriptor Type: 2\nApplication Identifier: Padus PFC\n");
            File.WriteAllText(VolumeLog, text.ToString(), Encoding.Latin1); var captures = new StringBuilder("========== Check Volume Descriptor ==========\n"); foreach (int lba in Enumerable.Range(16, 11)) Dump(captures, lba, native[lba]); File.WriteAllText(Main, captures.ToString());
        }
        public async Task<string> Diagnose()
        {
            var type = typeof(DicJolietPadusOrderingRecoveryService); var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            object? Call(string name, params object?[] args) => type.GetMethod(name, flags)!.Invoke(null, args);
            var nativeFacts = Call("ReadNative", Inspection, CancellationToken.None); if (nativeFacts is null) return "native declined";
            if (!(bool)Call("HasLoggedPadusEvidence", Inspection, nativeFacts)!) return "marker declined";
            var task = (Task)Call("ObserveSources", Inspection, nativeFacts, Matches, Source, CancellationToken.None)!; await task; var sources = task.GetType().GetProperty("Result")!.GetValue(task); if (sources is null) return "sources declined";
            var view = Call("ReadNamespace", Inspection, nativeFacts, sources, Array.Empty<ImageBytePatch>(), CancellationToken.None); if (view is null) return "namespace declined";
            if (DicJolietNativeNamespace.AllowedCells(Inspection, (DicJolietNativeNamespace.NativeEvidence)nativeFacts,
                (DicJolietNativeNamespace.NamespaceView)view) is null) return "window declined";
            return "basic guards close; current=" + Current.Strategy + "; evidence=" + Call("HasSourceOrderingEvidence", sources);
        }
        private byte[] Raw(byte[][] payloads) { var output = new byte[payloads.Length * 2352]; for (int lba = 0; lba < payloads.Length; lba++) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payloads[lba], output.AsSpan(lba * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payloads[lba], 0, 0, 8, 0, output.AsSpan(lba * 2352, 2352)); } return output; }
        private static uint Table(byte[] bytes, (string Path, uint Extent, ushort Parent)[] rows, bool big, bool unicode) { int p = 0; foreach (var r in rows) { byte[] id = r.Path.Length == 0 ? [0] : (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetBytes(Leaf(r.Path)); bytes[p] = (byte)id.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(p + 2), r.Extent); BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(p + 6), r.Parent); } else { BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(p + 2), r.Extent); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(p + 6), r.Parent); } id.CopyTo(bytes, p + 8); p += 8 + id.Length + (id.Length & 1); } return (uint)p; }
        private static void Add(byte[][] output, uint extent, ref int position, uint address, uint bytes, bool directory, byte[] name) { int count = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); if (position % 2048 + count > 2048) position = (position / 2048 + 1) * 2048; position += Record(output[extent + position / 2048].AsSpan(position % 2048), address, bytes, directory, name); }
        private static void Dump(StringBuilder text, int lba, byte[] bytes) { text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel =========="); for (int p = 0; p < bytes.Length; p += 16) text.AppendLine($"{p:X4} : " + string.Join(' ', bytes.AsSpan(p, Math.Min(16, bytes.Length - p)).ToArray().Select(b => b.ToString("X2")))); }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private static string Parent(string path) { int n = path.LastIndexOf('/'); return n < 0 ? "" : path[..n]; }
    private static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static void Both(Span<byte> bytes, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    private static int Record(Span<byte> output, uint extent, uint length, bool directory, byte[] name) { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var r = output[..n]; r.Clear(); r[0] = (byte)n; Both(r[2..], extent); Both(r[10..], length); r[18] = 98; r[19] = r[20] = r[28] = r[31] = 1; r[25] = directory ? (byte)2 : (byte)0; r[32] = (byte)name.Length; name.CopyTo(r[33..]); return n; }
    private sealed class Inline(Action<string> action) : IProgress<string> { public void Report(string value) => action(value); }
}
