using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicPrassiCdRepRecoveryTests
{
    [Fact]
    public void EmptyFolderCandidatesExcludeOnlyIndependentLiteralOwners()
    {
        string[] candidates = ["INSTALL", "INSTALL SHIELD"];
        Assert.Equal(["INSTALL SHIELD"], DicLogImportService.ExcludeIndependentlyOwnedEmptyDirectoryCandidates(candidates,
            [("INSTALL", "INSTALL", 25)]));
        Assert.Equal(candidates, DicLogImportService.ExcludeIndependentlyOwnedEmptyDirectoryCandidates(candidates,
            [("INSTALL", "INSTAL~2", 25)])); // A weak alias claim cannot manufacture uniqueness.
        Assert.Equal(candidates, DicLogImportService.ExcludeIndependentlyOwnedEmptyDirectoryCandidates(candidates,
            [("INSTALL", "INSTALL", 25), ("INSTALL", "INSTALL", 26)]));
        Assert.Equal(["INSTALL SHIELD", "INSTALL SETUP"], DicLogImportService.ExcludeIndependentlyOwnedEmptyDirectoryCandidates(
            ["INSTALL", "INSTALL SHIELD", "INSTALL SETUP"], [("INSTALL", "INSTALL", 25)]));
    }

    [Theory]
    [InlineData("Prassi CD Rep 1.5 Build 094", "%/@", true)]
    [InlineData("PRASSI CD-REP 2.0", "%/@", true)]
    [InlineData("Prassi PrimoCD", "%/@", false)]
    [InlineData("PowerISO", "%/@", false)]
    [InlineData("Prassi CD Rep 1.5", "%/E", false)]
    public void IdentityAndFinitePoliciesRemainSeparateFromDefaultPrassiProfile(string application, string escape, bool eligible)
    {
        var descriptor = new byte[2048]; descriptor[0] = 2; descriptor[6] = 1;
        "CD001"u8.CopyTo(descriptor.AsSpan(1)); Encoding.ASCII.GetBytes(escape).CopyTo(descriptor, 88);
        Assert.Equal(eligible, DicPrassiCdRepRecoveryService.MatchesIdentity(application, descriptor));
        var policies = DicPrassiCdRepRecoveryService.CandidateVariations(); Assert.Equal(4, policies.Count);
        Assert.All(policies, policy =>
        {
            Assert.Equal(JolietRecordOrdering.LowercaseFoldedUcs2Identifier, policy.RecordOrdering);
            Assert.Contains(policy.PathTableOrdering, new[] { JolietPathTableOrdering.PreservePrimaryDirectoryOrder, JolietPathTableOrdering.LowercaseFoldedUcs2Identifier });
            Assert.Equal(JolietDirectoryAllocation.ContiguousDepthFirst, policy.DirectoryAllocation);
        });
        Assert.Equal(new[] { true, false, true, false }, policies.Select(policy => policy.AppendFileVersionSuffix));
    }

    [Fact]
    public void LiteralSiblingOwnershipRecoversEmptyFolderAndDeclaredTableLength()
    {
        using var fixture = new Fixture(); var generated = File.ReadAllBytes(fixture.Image);
        Assert.Contains(fixture.Update.Warnings, warning => warning.Contains("1 name(s) came from retained source folders"));
        Assert.True(generated.AsSpan(28 * 2048, 120).IndexOf(Encoding.BigEndianUnicode.GetBytes("INSTALL SHIELD")) >= 0);
        Assert.Equal(120u, BinaryPrimitives.ReadUInt32LittleEndian(generated.AsSpan(17 * 2048 + 132)));
        Assert.DoesNotContain(fixture.Update.Warnings, warning => warning.Contains("after 108 encoded bytes"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyDirectoryOwnershipDistinguishesZeroLengthFilesFromDirectoryAliases(bool directoryAlias)
    {
        using var fixture = new Fixture(sharedExtentDirectoryAlias: directoryAlias, sharedExtentZeroFile: !directoryAlias);
        byte[] image = File.ReadAllBytes(fixture.Image);
        bool restored = image.AsSpan(28 * 2048, 120).IndexOf(Encoding.BigEndianUnicode.GetBytes("INSTALL SHIELD")) >= 0;
        Assert.Equal(!directoryAlias, restored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("MD5")]
    [InlineData("SHA1")]
    public async Task FiniteCandidateMatchesIndependentExpectedTreeAndRequiresEveryHash(string? wrong)
    {
        using var fixture = new Fixture(); byte[] baseline = File.ReadAllBytes(fixture.Image);
        var inspection = fixture.Expected();
        if (wrong == "MD5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
        if (wrong == "SHA1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
        var result = await new DicPrassiCdRepRecoveryService().TryRecoverAsync(inspection, fixture.Matches, fixture.Sources, fixture.Image);
        Assert.Equal(wrong is null, result is not null);
        if (result is not null) Assert.Equal(fixture.Image, result.FilePath);
        Assert.Equal(wrong is null ? fixture.Target : baseline, File.ReadAllBytes(fixture.Image));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.prassi-cdrep-candidate"));
        // Primary descriptors/directories, file payloads and gaps are retained.
        foreach (int lba in new[] { 16, 19, 20, 21, 22, 23, 24, 25, 26, 60, 61, 62, 63, 64, 70 })
            Assert.Equal(baseline.AsSpan(lba * 2048, 2048).ToArray(), File.ReadAllBytes(fixture.Image).AsSpan(lba * 2048, 2048).ToArray());
    }

    [Theory]
    [InlineData("strong")]
    [InlineData("source")]
    [InlineData("capture")]
    [InlineData("identity")]
    public async Task MissingEvidenceAndCapturedMetadataDoNotModifyBaseline(string reason)
    {
        using var fixture = new Fixture(); var inspection = fixture.Expected(); var matches = fixture.Matches;
        if (reason == "strong") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (reason == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 28 } };
        if (reason == "source") matches = new Dictionary<string, SkeletonSourceMatch>();
        if (reason == "identity")
        {
            byte[] image = File.ReadAllBytes(fixture.Image); image.AsSpan(16 * 2048 + 574, 128).Fill((byte)' ');
            "UNRELATED"u8.CopyTo(image.AsSpan(16 * 2048 + 574)); File.WriteAllBytes(fixture.Image, image);
        }
        byte[] baseline = File.ReadAllBytes(fixture.Image);
        Assert.Null(await new DicPrassiCdRepRecoveryService().TryRecoverAsync(inspection, matches, fixture.Sources, fixture.Image));
        Assert.Equal(baseline, File.ReadAllBytes(fixture.Image));
    }

    [Fact]
    public async Task CancellationPreservesBaselineAndCleansCandidate()
    {
        using var fixture = new Fixture(); byte[] baseline = File.ReadAllBytes(fixture.Image);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicPrassiCdRepRecoveryService().TryRecoverAsync(
            fixture.Expected(), fixture.Matches, fixture.Sources, fixture.Image, progress: new CancelProgress(cancel), cancellationToken: cancel.Token));
        Assert.Equal(baseline, File.ReadAllBytes(fixture.Image)); Assert.Empty(Directory.GetFiles(fixture.Root, "*.prassi-cdrep-candidate"));
    }

    [Theory]
    [InlineData("base")]
    [InlineData("baseline")]
    public async Task UnprovenAddressMappingAndStaleBaselineLengthAreRefused(string reason)
    {
        using var fixture = new Fixture(); byte[] original = File.ReadAllBytes(fixture.Image);
        var inspection = fixture.Expected(); HashCalculationResult? baseline = null;
        if (reason == "base") inspection = inspection with { BaseLba = 1 };
        else baseline = new(fixture.Image, original.Length - 1, new Dictionary<string, string> { ["CRC32"] = Crc32.Compute(original).ToString("x8") });
        Assert.Null(await new DicPrassiCdRepRecoveryService().TryRecoverAsync(inspection, fixture.Matches, fixture.Sources, fixture.Image, baseline));
        Assert.Equal(original, File.ReadAllBytes(fixture.Image));
    }

    [Fact]
    public void PartialMainInfoEvidenceProtectsKnownPayloadBytes()
    {
        using var fixture = new Fixture(); byte[] baseline = File.ReadAllBytes(fixture.Image);
        byte[] before = baseline.AsSpan(28 * 2048, 2048).ToArray(), after = fixture.Target.AsSpan(28 * 2048, 2048).ToArray();
        int changed = Enumerable.Range(0, 2048).First(index => before[index] != after[index]);
        var known = new bool[2048]; known[changed] = true;
        var data = (byte[])before.Clone(); var evidence = new Dictionary<long, (byte[] Data, bool[] Known)> { [28] = (data, known) };
        var patch = new ImageBytePatch(28 * 2048, before, after);
        Assert.True(DicPrassiCdRepRecoveryService.Protected(fixture.Expected(), patch, evidence));
        data[changed] = after[changed]; Assert.False(DicPrassiCdRepRecoveryService.Protected(fixture.Expected(), patch, evidence));
        known[changed] = false; Assert.False(DicPrassiCdRepRecoveryService.Protected(fixture.Expected(), patch, evidence));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task RawMode1IsVerifiedWhileUnprovenXaModesAndConflictingCopiesDecline(int mode, bool malformedXa)
    {
        using var fixture = new Fixture();
        byte[] Raw(byte[] cooked)
        {
            var raw = new byte[80 * 2352];
            for (int lba = 0; lba < 80; lba++)
                if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, cooked.AsSpan(lba * 2048, 2048), raw.AsSpan(lba * 2352, 2352));
                else SkeletonResurrectionService.BuildMode2Form1Sector(lba, cooked.AsSpan(lba * 2048, 2048), 0, 0, 8, 0, raw.AsSpan(lba * 2352, 2352));
            return raw;
        }
        byte[] baseline = Raw(File.ReadAllBytes(fixture.Image)), target = Raw(fixture.Target);
        if (malformedXa) baseline[17 * 2352 + 20] ^= 1;
        File.WriteAllBytes(fixture.Image, baseline);
        var inspection = fixture.Inspection with { ImageKind = SkeletonImageKind.Raw2352, SectorSize = 2352,
            ExpectedImageCrc32 = Crc32.Compute(target).ToString("x8"), ExpectedImageMd5 = Convert.ToHexString(MD5.HashData(target)), ExpectedImageSha1 = Convert.ToHexString(SHA1.HashData(target)) };
        var result = await new DicPrassiCdRepRecoveryService().TryRecoverAsync(inspection, fixture.Matches, fixture.Sources, fixture.Image);
        Assert.Equal(mode == 1, result is not null); Assert.Equal(mode == 1 ? target : baseline, File.ReadAllBytes(fixture.Image));
    }

    private sealed class CancelProgress(CancellationTokenSource cancel) : IProgress<string>
    { public void Report(string value) { if (value.StartsWith("CD REP: Testing")) cancel.Cancel(); } }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "prassi-cdrep-" + Guid.NewGuid().ToString("N"));
        internal string Image => Path.Combine(Root, "skeleton.iso");
        internal string Sources => Path.Combine(Root, "files");
        internal SkeletonInspectionResult Inspection { get; }
        internal IReadOnlyDictionary<string, SkeletonSourceMatch> Matches { get; }
        internal DicJolietNameUpdateResult Update { get; }
        internal byte[] Target { get; }
        private static readonly byte[] Date = [124, 1, 2, 3, 4, 5, 0];
        internal Fixture(bool sharedExtentDirectoryAlias = false, bool sharedExtentZeroFile = false)
        {
            Directory.CreateDirectory(Root); Directory.CreateDirectory(Sources);
            var image = new byte[80 * 2048]; Descriptor(image, 16, false); Descriptor(image, 17, true);
            image[18 * 2048] = 255; "CD001"u8.CopyTo(image.AsSpan(18 * 2048 + 1)); image[18 * 2048 + 6] = 1;
            var nodes = new[] { ("", 21, 1), ("ALPHA", 22, 1), ("BETA", 24, 1), ("INSTALL", 25, 1), ("INSTAL~1", 26, 1), ("CHILD", 23, 2) };
            var log = new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 80\nPath Table Size: 82\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\n");
            int table = 0;
            foreach (var (name, extent, parent) in nodes)
            {
                byte[] id = name == "" ? [0] : Encoding.ASCII.GetBytes(name);
                WritePath(image.AsSpan(19 * 2048 + table), id, extent, parent, false);
                WritePath(image.AsSpan(20 * 2048 + table), id, extent, parent, true);
                table += 8 + id.Length + id.Length % 2;
                log.Append($"Length of Directory Identifier: {id.Length}\nPosition of Extent: {extent}\nNumber of Upper Directory: {parent}\nDirectory Identifier: {(name == "" ? "\0" : name)}\n");
            }
            foreach (var (_, extent, parent) in nodes)
            {
                int parentExtent = nodes[parent - 1].Item2; int offset = extent * 2048;
                int used = Record(image.AsSpan(offset), extent, 2048, [0], true);
                Record(image.AsSpan(offset + used), parentExtent, 2048, [1], true);
            }
            int p = 21 * 2048 + 68;
            foreach (var record in new[] { ("A.BIN;1", 60, false), ("ALPHA", 22, true), ("BETA", 24, true), ("INSTALL", 25, true), ("INSTAL~1", 26, true), ("_F.BIN;1", 61, false) })
                p += Record(image.AsSpan(p), record.Item2, record.Item3 ? 2048 : 3, Encoding.ASCII.GetBytes(record.Item1), record.Item3);
            if (sharedExtentDirectoryAlias || sharedExtentZeroFile)
                Record(image.AsSpan(p), 26, sharedExtentDirectoryAlias ? 2048 : 0, Encoding.ASCII.GetBytes("SHARED"), sharedExtentDirectoryAlias);
            Record(image.AsSpan(22 * 2048 + 68), 23, 2048, "CHILD"u8.ToArray(), true);
            Record(image.AsSpan(23 * 2048 + 68), 62, 3, "C.BIN;1"u8.ToArray(), false);
            Record(image.AsSpan(24 * 2048 + 68), 63, 3, "Z.BIN;1"u8.ToArray(), false);
            Record(image.AsSpan(25 * 2048 + 68), 64, 3, "X.BIN;1"u8.ToArray(), false);
            string logPath = Path.Combine(Root, "disc_volDesc.txt"); File.WriteAllText(logPath, log.ToString());
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var item in new[] { ("A.BIN", "A.BIN", 60), ("_F.BIN", "_F.BIN", 61), ("ALPHA/CHILD/C.BIN", "alpha/Child/C.BIN", 62), ("BETA/Z.BIN", "BETA/Z.BIN", 63), ("INSTALL/X.BIN", "INSTALL/X.BIN", 64) })
            {
                string source = Path.Combine(Sources, item.Item2.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(source)!); File.WriteAllText(source, "abc");
                "abc"u8.CopyTo(image.AsSpan(item.Item3 * 2048));
                var entry = new SkeletonContentEntry("/" + item.Item1, (uint)item.Item3, 3, null, null, RequiresSource: true, IsoOriginalPath: "/" + item.Item1);
                entries.Add(entry); matches[entry.Path] = new(entry, source, "", false, "ISO9660 exact relative path+filename+size", item.Item2);
            }
            Directory.CreateDirectory(Path.Combine(Sources, "INSTALL SHIELD")); File.WriteAllBytes(Image, image);
            Inspection = new(Image, logPath, SkeletonImageKind.Cooked2048, 2048, 0, 80, entries, "TEST", entries.Count, 0, SkeletonSourceKind.DiscImageCreator);
            Matches = matches;
            Update = new DicLogImportService().ApplyMatchedJolietNamesAsync(Inspection, Matches, Sources).GetAwaiter().GetResult();
            Assert.True(Update.Updated, string.Join(" | ", Update.Warnings));
            Target = File.ReadAllBytes(Image); Target.AsSpan(28 * 2048, 8 * 2048).Clear();
            // Independent expected path numbering and depth-first placement.
            var joliet = new[] { ("", 30, 1), ("alpha", 31, 1), ("BETA", 33, 1), ("INSTALL", 34, 1), ("INSTALL SHIELD", 35, 1), ("Child", 32, 2) };
            table = 0;
            foreach (var (name, extent, parent) in joliet)
            {
                byte[] id = name == "" ? [0] : Encoding.BigEndianUnicode.GetBytes(name);
                WritePath(Target.AsSpan(28 * 2048 + table), id, extent, parent, false); WritePath(Target.AsSpan(29 * 2048 + table), id, extent, parent, true);
                table += 8 + id.Length + id.Length % 2;
                int used = Record(Target.AsSpan(extent * 2048), extent, 2048, [0], true);
                Record(Target.AsSpan(extent * 2048 + used), joliet[parent - 1].Item2, 2048, [1], true);
            }
            p = 30 * 2048 + 68;
            foreach (var record in new[] { ("_F.BIN;1", 61, false), ("A.BIN;1", 60, false), ("alpha", 31, true), ("BETA", 33, true), ("INSTALL", 34, true), ("INSTALL SHIELD", 35, true) })
                p += Record(Target.AsSpan(p), record.Item2, record.Item3 ? 2048 : 3, Encoding.BigEndianUnicode.GetBytes(record.Item1), record.Item3);
            Record(Target.AsSpan(31 * 2048 + 68), 32, 2048, Encoding.BigEndianUnicode.GetBytes("Child"), true);
            Record(Target.AsSpan(32 * 2048 + 68), 62, 3, Encoding.BigEndianUnicode.GetBytes("C.BIN;1"), false);
            Record(Target.AsSpan(33 * 2048 + 68), 63, 3, Encoding.BigEndianUnicode.GetBytes("Z.BIN;1"), false);
            Record(Target.AsSpan(34 * 2048 + 68), 64, 3, Encoding.BigEndianUnicode.GetBytes("X.BIN;1"), false);
        }
        internal SkeletonInspectionResult Expected() => Inspection with { ExpectedImageCrc32 = Crc32.Compute(Target).ToString("x8"), ExpectedImageMd5 = Convert.ToHexString(MD5.HashData(Target)), ExpectedImageSha1 = Convert.ToHexString(SHA1.HashData(Target)) };
        private static void Descriptor(byte[] image, int sector, bool joliet)
        {
            var p = image.AsSpan(sector * 2048, 2048); p[0] = joliet ? (byte)2 : (byte)1; "CD001"u8.CopyTo(p[1..]); p[6] = 1;
            Both32(p[80..], 80); Both16(p[120..], 1); Both16(p[124..], 1); Both16(p[128..], 2048); Both32(p[132..], joliet ? 120 : 82);
            BinaryPrimitives.WriteUInt32LittleEndian(p[140..], joliet ? 28u : 19u); BinaryPrimitives.WriteUInt32BigEndian(p[148..], joliet ? 29u : 20u);
            if (joliet) "%/@"u8.CopyTo(p[88..]);
            Record(p[156..], joliet ? 30 : 21, 2048, [0], true); p.Slice(574, 128).Fill((byte)' '); "Prassi CD Rep 1.5 Build 094"u8.CopyTo(p[574..]);
        }
        private static void WritePath(Span<byte> p, byte[] id, int extent, int parent, bool big)
        { p[0] = (byte)id.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(p[2..], (uint)extent); BinaryPrimitives.WriteUInt16BigEndian(p[6..], (ushort)parent); } else { BinaryPrimitives.WriteUInt32LittleEndian(p[2..], (uint)extent); BinaryPrimitives.WriteUInt16LittleEndian(p[6..], (ushort)parent); } id.CopyTo(p[8..]); }
        private static int Record(Span<byte> p, int extent, int bytes, byte[] id, bool directory)
        { int length = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0); p[..length].Clear(); p[0] = (byte)length; Both32(p[2..], extent); Both32(p[10..], bytes); Date.CopyTo(p[18..]); p[25] = directory ? (byte)2 : (byte)0; Both16(p[28..], 1); p[32] = (byte)id.Length; id.CopyTo(p[33..]); return length; }
        private static void Both32(Span<byte> p, int n) { BinaryPrimitives.WriteUInt32LittleEndian(p, (uint)n); BinaryPrimitives.WriteUInt32BigEndian(p[4..], (uint)n); }
        private static void Both16(Span<byte> p, int n) { BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)n); BinaryPrimitives.WriteUInt16BigEndian(p[2..], (ushort)n); }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
