using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietPrimaryOrderRecoveryTests
{
    [Theory] [InlineData(1, false)] [InlineData(2, false)] [InlineData(1, true)] [InlineData(2, true)]
    public async Task UniformNativeVersionOmissionWorksWithoutChangingOrderingOrAllocation(int mode, bool singleFile)
    {
        using var f = await Fixture.Create(mode, singleFile ? "single-file" : "none");
        var expected = await VersionOnlyTarget(f); var messages = new List<string>();
        var inspection = f.Inspection with { ExpectedImageCrc32 = expected.Hashes["CRC32"],
            ExpectedImageMd5 = expected.Hashes["MD5"], ExpectedImageSha1 = expected.Hashes["SHA-1"] };
        bool? result = await new DicRebuildRecoveryService().TryRecoverAsync(inspection, f.Built, f.Matches,
            f.Sources, f.Current, false, f.Baseline, new Immediate(messages));
        Assert.True(result, string.Join(" | ", messages));
        Assert.Equal(File.ReadAllBytes(expected.FilePath), File.ReadAllBytes(f.Image));
        Assert.Contains(messages, text => text.StartsWith("JOLIET NATIVE VERSIONS MATCHED:"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.native-versions-candidate"));
    }

    [Theory]
    [InlineData("md5")] [InlineData("sha1")] [InlineData("no-strong")]
    [InlineData("capture")] [InlineData("raw-fault")] [InlineData("source-missing")]
    [InlineData("native-versioned")] [InlineData("versioned-profile")]
    public async Task UniformVersionOmissionRetainsEvidenceAndHashGuards(string fault)
    {
        using var f = await Fixture.Create(1, fault);
        var expected = await VersionOnlyTarget(f);
        var inspection = f.Inspection with { ExpectedImageCrc32 = expected.Hashes["CRC32"],
            ExpectedImageMd5 = expected.Hashes["MD5"], ExpectedImageSha1 = expected.Hashes["SHA-1"] };
        if (fault == "md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "no-strong") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 30 } };
        if (fault == "raw-fault") inspection = inspection with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { 30 } };
        if (fault == "source-missing") File.Delete(f.Matches.First().Value.SourcePath);
        byte[] before = File.ReadAllBytes(f.Image);
        Assert.Null(await new DicJolietPrimaryOrderRecoveryService().TryRecoverAsync(inspection,
            f.Image, f.Matches, f.Sources, f.Current, f.Baseline));
        Assert.Equal(before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.native-versions-candidate"));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task UniformVersionOmissionRechecksSourcesAndCancellationBeforeAcceptance(bool cancel)
    {
        using var f = await Fixture.Create(1); var expected = await VersionOnlyTarget(f);
        var inspection = f.Inspection with { ExpectedImageCrc32 = expected.Hashes["CRC32"],
            ExpectedImageMd5 = expected.Hashes["MD5"], ExpectedImageSha1 = expected.Hashes["SHA-1"] };
        byte[] before = File.ReadAllBytes(f.Image); using var stop = new CancellationTokenSource(); bool reached = false;
        var progress = new Callback(text =>
        {
            if (!text.StartsWith("JOLIET NATIVE VERSIONS: Complete")) return;
            reached = true;
            if (cancel) stop.Cancel();
            else { string path = f.Matches.First().Value.SourcePath; File.WriteAllBytes(path, Enumerable.Repeat((byte)199, 12).ToArray()); File.SetLastWriteTimeUtc(path, f.Time.UtcDateTime); }
        });
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DicJolietPrimaryOrderRecoveryService().TryRecoverAsync(inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress, stop.Token));
        else Assert.Null(await new DicJolietPrimaryOrderRecoveryService().TryRecoverAsync(inspection,
            f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress));
        Assert.True(reached); Assert.Equal(before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.native-versions-candidate"));
    }

    private static async Task<HashCalculationResult> VersionOnlyTarget(Fixture f)
    {
        var importer = new DicLogImportService();
        var preview = await importer.PreviewMatchedJolietVariationAsync(f.Inspection, f.Matches, f.Sources, false,
            new(f.Current.RecordOrdering!.Value, f.Current.PathTableOrdering!.Value, false, JolietNameShortening.Preserve, false));
        Assert.True(preview.Update.Updated); Assert.NotEmpty(preview.Patches);
        string path = Path.Combine(f.Root, "version-only-target.bin");
        await importer.MaterializeJolietPreviewAsync(f.Image, path, preview);
        return await new HashCalculationService().CalculateAsync(path, new());
    }

    [Theory] [InlineData(1)] [InlineData(2)]
    public async Task PublicPipelineRequiresTheSingleJointPolicyAndPreservesCapturedRawData(int mode)
    {
        using var f = await Fixture.Create(mode);
        await f.AssertIndependentControlsFail(); var messages = new List<string>();
        bool? result = await new DicRebuildRecoveryService().TryRecoverAsync(f.Inspection, f.Built, f.Matches, f.Sources,
            f.Current, false, f.Baseline, new Immediate(messages));
        Assert.True(result, string.Join(" | ", messages)); Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
        Assert.Contains(messages, s => s.StartsWith("JOLIET PRIMARY DFS: Complete"));
        Assert.Contains(messages, s => s.Contains("JOLIET PRIMARY DFS: Only uniform"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.primary-order-candidate"));
    }

    [Theory]
    [InlineData("md5")] [InlineData("sha1")] [InlineData("crc")] [InlineData("no-strong")]
    [InlineData("size")] [InlineData("missing")] [InlineData("untrusted")] [InlineData("unsafe")]
    [InlineData("source-image")] [InlineData("source-missing")] [InlineData("source-size")] [InlineData("source-time")]
    [InlineData("extra-file")] [InlineData("extra-directory")] [InlineData("empty-directory")]
    [InlineData("native-versioned")] [InlineData("native-missing")] [InlineData("native-table")]
    [InlineData("profile")] [InlineData("no-inversion")] [InlineData("layout-gap")]
    [InlineData("capture")] [InlineData("raw-capture")] [InlineData("known-partial")]
    [InlineData("zero")] [InlineData("fill")] [InlineData("raw-fault")]
    [InlineData("padding")] [InlineData("file-time")] [InlineData("file-size")]
    [InlineData("mode")] [InlineData("protection")] [InlineData("source-hash")]
    public async Task UnsupportedOrUnverifiedPolicyLeavesTheBaselineAndMatchesUntouched(string fault)
        => await Reject(1, fault);

    [Theory] [InlineData("known-partial")] [InlineData("xa")] [InlineData("form2")] [InlineData("capture")]
    public async Task Mode2ProtectionGuardsAreRetained(string fault) => await Reject(2, fault);

    private static async Task Reject(int mode, string fault)
    {
        using var f = await Fixture.Create(mode, fault); var inspection = f.Inspection;
        var entry = f.Inspection.Entries.First(); string key = entry.Path;
        if (fault == "md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "crc") inspection = inspection with { ExpectedImageCrc32 = "00000000" };
        if (fault == "no-strong") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "size") inspection = inspection with { SectorCount = 99 };
        if (fault == "missing") f.Matches.Remove(key);
        if (fault == "untrusted") f.Matches[key] = f.Matches[key] with { MatchMethod = "unverified name hypothesis" };
        if (fault == "unsafe") f.Matches[key] = f.Matches[key] with { SourceRelativePath = "../files/Zebra.bin" };
        if (fault == "source-image") f.Matches[key] = f.Matches[key] with { SourceImageLba = 80 };
        if (fault == "source-missing") File.Delete(f.Matches[key].SourcePath);
        if (fault == "source-size") File.WriteAllBytes(f.Matches[key].SourcePath, [1]);
        if (fault == "source-time") File.SetLastWriteTimeUtc(f.Matches[key].SourcePath, DateTime.UtcNow);
        if (fault == "source-hash") { File.WriteAllBytes(f.Matches[key].SourcePath, Enumerable.Repeat((byte)222, 12).ToArray()); File.SetLastWriteTimeUtc(f.Matches[key].SourcePath, f.Time.UtcDateTime); }
        if (fault == "extra-file") File.WriteAllBytes(Path.Combine(f.Sources, "extra.bin"), [1]);
        if (fault == "extra-directory") Directory.CreateDirectory(Path.Combine(f.Sources, "extra"));
        if (fault == "empty-directory") Directory.Delete(Path.Combine(f.Sources, "FolderZ"));
        if (fault == "native-missing") inspection = inspection with { CompanionPaths = [] };
        if (fault == "native-table") f.Mutate(24, p => p[2] ^= 1);
        if (fault == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 30 } };
        if (fault == "raw-capture") inspection = inspection with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [30] = f.Frame(30) } };
        if (fault == "known-partial") f.PartialCapture();
        if (fault == "zero") inspection = inspection with { DicExactZeroSectorLbas = new HashSet<long> { 30 } };
        if (fault == "fill") inspection = inspection with { DicFill55ExceptHeaderLbas = new HashSet<long> { 30 } };
        if (fault == "raw-fault") inspection = inspection with { DicMode2Form1QFaultLbas = new HashSet<long> { 30 } };
        if (fault == "padding") f.Mutate(30, p => p[1900] = 99);
        if (fault is "file-time" or "file-size") f.Mutate(30, p => { int at = 68; if (fault == "file-time") p[at + 18]++; else Both(p.AsSpan(at + 10), 13); });
        if (fault == "mode") f.MutateRaw(30, p => p[15] = 0);
        if (fault == "protection") f.MutateRaw(30, p => p[2076] ^= 1);
        if (fault == "xa") f.MutateRaw(30, p => p[16] ^= 1);
        if (fault == "form2") f.MutateRaw(30, p => { p[18] |= 32; p[22] |= 32; });
        byte[] before = File.ReadAllBytes(f.Image); string names = string.Join('|', f.Matches.Select(p => p.Key + "=" + p.Value.SourcePath));
        var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var result = await new DicJolietPrimaryOrderRecoveryService().TryRecoverAsync(inspection, f.Image, f.Matches, f.Sources, f.Current, baseline);
        Assert.Null(result); Assert.Equal(before, File.ReadAllBytes(f.Image)); Assert.Equal(names, string.Join('|', f.Matches.Select(p => p.Key + "=" + p.Value.SourcePath)));
        Assert.Empty(Directory.GetFiles(f.Root, "*.primary-order-candidate"));
    }

    [Fact]
    public void RecordNormalizationPermitsOnlyUniformVersionRemovalAndDirectoryExtents()
    {
        byte[] FileRecord(string name)
        { var data = new byte[100]; int n = Record(data, 80, 12, false, Encoding.BigEndianUnicode.GetBytes(name)); Array.Resize(ref data, n + 2); data[0] += 2; data[^2] = 7; data[^1] = 9; return data; }
        var versioned = FileRecord("File.bin;1"); var bare = FileRecord("File.bin");
        Assert.Equal(bare, DicJolietPrimaryOrderRecoveryService.NormalizeRecord(versioned, true));
        Assert.Null(DicJolietPrimaryOrderRecoveryService.NormalizeRecord(bare, true));
        foreach (int index in new[] { 10, 18, 25, 28, bare.Length - 1 })
        { var changed = bare.ToArray(); changed[index] ^= 1; Assert.NotEqual(Convert.ToHexString(bare), Convert.ToHexString(DicJolietPrimaryOrderRecoveryService.NormalizeRecord(changed, false)!)); }
        byte[] a = new byte[34]; Record(a, 30, 2048, true, [0]); var b = a.ToArray(); Both(b.AsSpan(2), 31);
        Assert.Equal(DicJolietPrimaryOrderRecoveryService.NormalizeRecord(a, false), DicJolietPrimaryOrderRecoveryService.NormalizeRecord(b, false));
        Both(b.AsSpan(10), 4096); Assert.NotEqual(Convert.ToHexString(DicJolietPrimaryOrderRecoveryService.NormalizeRecord(a, false)!), Convert.ToHexString(DicJolietPrimaryOrderRecoveryService.NormalizeRecord(b, false)!));
    }

    [Fact]
    public async Task SourceMutationAndCancellationCannotCommitAProvenCandidate()
    {
        foreach (bool cancel in new[] { false, true })
        {
            using var f = await Fixture.Create(2); byte[] before = File.ReadAllBytes(f.Image); using var stop = new CancellationTokenSource(); bool reached = false;
            var progress = new Callback(s => { if (!s.StartsWith("JOLIET PRIMARY DFS: Complete")) return; reached = true;
                if (cancel) stop.Cancel(); else { File.WriteAllBytes(f.Matches.First().Value.SourcePath, Enumerable.Repeat((byte)199, 12).ToArray()); File.SetLastWriteTimeUtc(f.Matches.First().Value.SourcePath, f.Time.UtcDateTime); } });
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicJolietPrimaryOrderRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress, stop.Token));
            else Assert.Null(await new DicJolietPrimaryOrderRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress));
            Assert.True(reached); Assert.Equal(before, File.ReadAllBytes(f.Image)); Assert.Empty(Directory.GetFiles(f.Root, "*.primary-order-candidate"));
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "primary-order-" + Guid.NewGuid().ToString("N"));
        public string Sources => Path.Combine(Root, "files"); public string Image => Path.Combine(Root, "baseline.bin"); public string Target => Path.Combine(Root, "target.bin");
        public DateTimeOffset Time { get; } = new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public SkeletonInspectionResult Inspection = null!; public Dictionary<string, SkeletonSourceMatch> Matches = null!;
        public DicJolietNameUpdateResult Current = null!; public HashCalculationResult Baseline = null!; public SkeletonResurrectionResult Built = null!;
        private int mode; private string main = "";
        private static readonly (string Native, string Source, ushort Parent)[] Dirs = [("", "", 1), ("FOLDERA", "FolderA", 1), ("FOLDERZ", "FolderZ", 1), ("FOLDERA/NEST", "FolderA/Nest", 2)];

        public static async Task<Fixture> Create(int mode, string fault = "none")
        {
            var f = new Fixture { mode = mode }; Directory.CreateDirectory(f.Sources); foreach (var d in Dirs.Skip(1)) Directory.CreateDirectory(Path.Combine(f.Sources, d.Source.Replace('/', Path.DirectorySeparatorChar)));
            var native = Enumerable.Range(0, 100).Select(_ => new byte[2048]).ToArray(); var entries = new List<SkeletonContentEntry>();
            var facts = new[] { (Native: "ZEBRA.BIN", Source: "Zebra.bin", Extent: 80u), (Native: "ALPHA.BIN", Source: "Alpha.bin", Extent: 81u), (Native: "FOLDERA/NEST/INSIDE.DAT", Source: "FolderA/Nest/Inside.dat", Extent: 82u) };
            if (fault == "single-file") facts = facts.Take(1).ToArray();
            foreach (var file in facts)
            {
                var data = Enumerable.Repeat((byte)file.Extent, 12).ToArray(); string path = Path.Combine(f.Sources, file.Source.Replace('/', Path.DirectorySeparatorChar)); File.WriteAllBytes(path, data); File.SetLastWriteTimeUtc(path, f.Time.UtcDateTime);
                entries.Add(new("/" + file.Native, file.Extent, data.Length, Convert.ToHexString(SHA1.HashData(data)), null, RequiresSource: true, RecordingTime: f.Time, IsoOriginalPath: "/" + file.Native));
            }
            uint nativeSize = Table(native[24], Dirs.Select((d, n) => (d.Native, (uint)(20 + n), d.Parent)).ToArray(), false, false); Table(native[25], Dirs.Select((d, n) => (d.Native, (uint)(20 + n), d.Parent)).ToArray(), true, false);
            uint tl = fault == "layout-gap" ? 36u : 34u, tm = tl + 1;
            var target = native.Select(b => b.ToArray()).ToArray(); var next = new Dictionary<string, uint>(StringComparer.Ordinal) { [""] = 30, ["FolderA"] = 31, ["FolderA/Nest"] = 32, ["FolderZ"] = 33 };
            uint svdSize = Table(target[tl], Dirs.Select(d => (d.Source, next[d.Source], d.Parent)).ToArray(), false, true); Table(target[tm], Dirs.Select(d => (d.Source, next[d.Source], d.Parent)).ToArray(), true, true);
            foreach (int lba in new[] { 16, 17 })
            {
                var p = native[lba]; p[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1; Both(p.AsSpan(80), 100); Both(p.AsSpan(132), lba == 16 ? nativeSize : svdSize); p[120] = p[123] = p[124] = p[127] = 1; p[129] = p[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(140), lba == 16 ? 24u : tl); BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(144), lba == 16 ? 24u : tl);
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(148), lba == 16 ? 25u : tm); BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(152), lba == 16 ? 25u : tm); Record(p.AsSpan(156), lba == 16 ? 20u : 30u, 2048, true, [0]);
                if (fault == "profile") "NERO BURNING ROM"u8.CopyTo(p.AsSpan(574));
                // The omission guard needs a versioned baseline. Nero follows the unversioned primary names.
                if (fault == "versioned-profile") "EASY CD CREATOR"u8.CopyTo(p.AsSpan(574));
            }
            "%/@"u8.CopyTo(native[17].AsSpan(88)); native[18][0] = 255; "CD001"u8.CopyTo(native[18].AsSpan(1)); native[18][6] = 1;
            for (int n = 0; n < Dirs.Length; n++)
            {
                var dir = Dirs[n]; int at = 0; uint extent = (uint)(20 + n); Add(native, extent, ref at, extent, true, [0]); Add(native, extent, ref at, (uint)(20 + dir.Parent - 1), true, [1]);
                var rows = Dirs.Select((d, index) => (d, index)).Where(v => v.index > 0 && v.d.Parent == n + 1).Select(v => (Name: Leaf(v.d.Native), Extent: (uint)(20 + v.index), Directory: true))
                    .Concat(facts.Where(v => Parent(v.Native) == dir.Native).Select(v => (Name: Leaf(v.Native) + (fault == "native-versioned" ? ";1" : ""), v.Extent, Directory: false))).ToArray();
                if (fault == "no-inversion") rows = rows.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var row in rows) Add(native, extent, ref at, row.Extent, row.Directory, Encoding.ASCII.GetBytes(row.Name));
                // Independently assemble the target in captured PRIMARY record
                // sequence, not by invoking the production metadata serializer.
                at = 0; extent = next[dir.Source]; Add(target, extent, ref at, extent, true, [0]); Add(target, extent, ref at, next[Dirs[dir.Parent - 1].Source], true, [1]);
                foreach (var row in rows)
                {
                    string name = row.Directory ? Leaf(Dirs.Single(v => v.Native == (dir.Native == "" ? row.Name : dir.Native + "/" + row.Name)).Source) : Leaf(facts.Single(v => v.Extent == row.Extent).Source);
                    Add(target, extent, ref at, row.Directory ? next[Dirs.Single(v => v.Native == (dir.Native == "" ? row.Name : dir.Native + "/" + row.Name)).Source] : row.Extent, row.Directory, Encoding.BigEndianUnicode.GetBytes(name));
                }
            }
            for (int n = 16; n <= 25; n++) target[n] = native[n].ToArray(); foreach (var file in facts) File.ReadAllBytes(Path.Combine(f.Sources, file.Source.Replace('/', Path.DirectorySeparatorChar))).CopyTo(target[file.Extent], 0);
            string original = Path.Combine(f.Root, "native.bin"), log = Path.Combine(f.Root, "disc_volDesc.txt"); f.main = Path.Combine(f.Root, "disc_mainInfo.txt");
            var originalBytes = Raw(native, mode); var targetBytes = Raw(target, mode); originalBytes[90 * 2352 + 14] ^= 1; targetBytes[90 * 2352 + 14] ^= 1;
            File.WriteAllBytes(original, originalBytes); File.WriteAllBytes(f.Target, targetBytes);
            var text = new StringBuilder($"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 100\nPath Table Size: {nativeSize}\nLocation of Occurrence of Path Table: 24\n========== LBA[000024, 0x00018]: Path Table Record ==========\n");
            foreach (var item in Dirs.Select((d, n) => (d, n))) { string name = item.n == 0 ? "\0" : Leaf(item.d.Native); text.Append($"Length of Directory Identifier: {name.Length}\nPosition of Extent: {20 + item.n}\nNumber of Upper Directory: {item.d.Parent}\nDirectory Identifier: {name}\n\n"); }
            File.WriteAllText(log, text.ToString()); var dump = new StringBuilder("========== Check Volume Descriptor ==========\n"); for (int n = 16; n <= 25; n++) Dump(dump, n, native[n]); File.WriteAllText(f.main, dump.ToString());
            var inspection = new SkeletonInspectionResult(original, log, SkeletonImageKind.Raw2352, 2352, 0, 100, entries, "TEST", entries.Count, 0, SkeletonSourceKind.DiscImageCreator,
                CompanionPaths: [f.main], DicExactRawSectorOverrides: new Dictionary<long, byte[]> { [90] = originalBytes.AsSpan(90 * 2352, 2352).ToArray() });
            var resurrection = new SkeletonResurrectionService(); f.Matches = (await resurrection.MatchSourcesAsync(inspection, f.Sources, true, true, false)).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase); Assert.Equal(facts.Length, f.Matches.Count);
            var importer = new DicLogImportService(); var initial = await importer.PreviewMatchedJolietNamesAsync(inspection, f.Matches, f.Sources, false); Assert.True(initial.Update.Updated); f.Current = initial.Update;
            string named = Path.Combine(f.Root, "named.bin"); await importer.MaterializeJolietPreviewAsync(original, named, initial); inspection = inspection with { MaterializedSkeletonPath = named };
            f.Built = await resurrection.ResurrectAsync(inspection, f.Matches, f.Image, false, deferEofRecovery: true); Assert.Equal(0, f.Built.MissingEntries);
            var wanted = await new HashCalculationService().CalculateAsync(f.Target, new()); f.Baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
            f.Inspection = inspection with { SkeletonPath = f.Image, MaterializedSkeletonPath = null, ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = wanted.Hashes["MD5"], ExpectedImageSha1 = wanted.Hashes["SHA-1"] };
            return f;
        }
        public async Task AssertIndependentControlsFail()
        {
            var importer = new DicLogImportService(); var screen = new ImageCrc32Patches(Baseline.FileLength, Convert.ToUInt32(Baseline.Hashes["CRC32"], 16)); uint wanted = Convert.ToUInt32(Inspection.ExpectedImageCrc32, 16);
            foreach (var policy in new[] {
                new JolietNamingVariation(JolietRecordOrdering.PreservePrimaryRecordOrder,Current.PathTableOrdering!.Value,false,JolietNameShortening.Preserve,false,DirectoryAllocation:JolietDirectoryAllocation.ContiguousPathTable,AllocateDirectoriesInRecordOrder:true),
                new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveUcs2Identifier,Current.PathTableOrdering!.Value,false,JolietNameShortening.Preserve,false,DirectoryAllocation:JolietDirectoryAllocation.ContiguousDepthFirst,AllocateDirectoriesInRecordOrder:true),
                new JolietNamingVariation(JolietRecordOrdering.PreservePrimaryRecordOrder,Current.PathTableOrdering!.Value,true,JolietNameShortening.Preserve,false,DirectoryAllocation:JolietDirectoryAllocation.ContiguousDepthFirst,AllocateDirectoriesInRecordOrder:true) })
            { var p = await importer.PreviewMatchedJolietVariationAsync(Inspection, Matches, Sources, false, policy); Assert.True(p.Update.Updated); Assert.NotEqual(wanted, screen.Calculate(p.Patches)); }
        }
        public byte[] Frame(int lba) => File.ReadAllBytes(Image).AsSpan(lba * 2352, 2352).ToArray();
        public void MutateRaw(int lba, Action<byte[]> mutate) { var all = File.ReadAllBytes(Image); var frame = all.AsSpan(lba * 2352, 2352).ToArray(); mutate(frame); frame.CopyTo(all, lba * 2352); File.WriteAllBytes(Image, all); }
        public void Mutate(int lba, Action<byte[]> mutate) => MutateRaw(lba, frame => { int u = mode == 1 ? 16 : 24; var payload = frame.AsSpan(u, 2048).ToArray(); mutate(payload); payload.CopyTo(frame, u); SkeletonResurrectionService.RebuildForm1ProtectionFields(frame); });
        public void PartialCapture()
        {
            var frame = Frame(30); CdPregapScrambleService.ScrambleSectorInPlace(frame); var shifted = new byte[2352]; frame.AsSpan(0, 1328).CopyTo(shifted.AsSpan(1024));
            var text = new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n"); Dump(text, 30, shifted); File.AppendAllText(main, text.ToString());
            var known = DicLogImportService.ReadFillEvidence(Inspection, default)[30]; Assert.True(known.Known[70]); Assert.False(known.Known[1900]);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private static uint Table(byte[] target, (string Path, uint Extent, ushort Parent)[] rows, bool big, bool unicode)
    { int at = 0; foreach (var row in rows) { var id = row.Path == "" ? new byte[] { 0 } : (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetBytes(Leaf(row.Path)); target[at] = (byte)id.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(target.AsSpan(at + 2), row.Extent); BinaryPrimitives.WriteUInt16BigEndian(target.AsSpan(at + 6), row.Parent); } else { BinaryPrimitives.WriteUInt32LittleEndian(target.AsSpan(at + 2), row.Extent); BinaryPrimitives.WriteUInt16LittleEndian(target.AsSpan(at + 6), row.Parent); } id.CopyTo(target, at + 8); at += 8 + id.Length + (id.Length & 1); } return (uint)at; }
    private static void Add(byte[][] target, uint extent, ref int at, uint address, bool directory, byte[] name) { at += Record(target[extent].AsSpan(at), address, directory ? 2048u : 12u, directory, name); }
    private static int Record(Span<byte> target, uint extent, uint length, bool directory, byte[] name) { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var r = target[..n]; r.Clear(); r[0] = (byte)n; Both(r[2..], extent); Both(r[10..], length); r[18] = 98; r[19] = r[20] = r[28] = r[31] = 1; r[25] = directory ? (byte)2 : (byte)0; r[32] = (byte)name.Length; name.CopyTo(r[33..]); return n; }
    private static byte[] Raw(byte[][] pages, int mode) { var all = new byte[pages.Length * 2352]; for (int lba = 0; lba < pages.Length; lba++) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, pages[lba], all.AsSpan(lba * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, pages[lba], 0, 0, 8, 0, all.AsSpan(lba * 2352, 2352)); } return all; }
    private static void Dump(StringBuilder text, int lba, byte[] bytes) { text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel =========="); for (int n = 0; n < bytes.Length; n += 16) text.AppendLine($"{n:X4} : " + string.Join(' ', bytes.AsSpan(n, Math.Min(16, bytes.Length - n)).ToArray().Select(b => b.ToString("X2")))); }
    private static void Both(Span<byte> b, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(b, value); BinaryPrimitives.WriteUInt32BigEndian(b[4..], value); }
    private static string Parent(string p) { int at = p.LastIndexOf('/'); return at < 0 ? "" : p[..at]; }
    private static string Leaf(string p) => p[(p.LastIndexOf('/') + 1)..];
    private sealed class Immediate(List<string> values) : IProgress<string> { public void Report(string value) => values.Add(value); }
    private sealed class Callback(Action<string> callback) : IProgress<string> { public void Report(string value) => callback(value); }
}
