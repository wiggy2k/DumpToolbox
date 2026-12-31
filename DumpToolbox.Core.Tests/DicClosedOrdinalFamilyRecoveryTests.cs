using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicClosedOrdinalFamilyRecoveryTests
{
    [Theory]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(1, "MD5")]
    [InlineData(2, "SHA1")]
    [InlineData(1, "source")]
    [InlineData(2, "missing")]
    [InlineData(1, "capture")]
    [InlineData(2, "aliases")]
    [InlineData(1, "nohash")]
    public async Task PublicPipelineFindsLexicalPolicyAndSourceDerivedEofBeforeIndividualFileLimit(int mode, string? obstacle)
    {
        using var fixture = await Fixture.Create(mode);
        var inspection = fixture.Inspection;
        if (obstacle == "MD5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
        if (obstacle == "SHA1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
        if (obstacle == "nohash") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (obstacle == "source") File.WriteAllBytes(Path.Combine(fixture.Source, "highlight10.bmp"), Enumerable.Repeat((byte)199, 12).ToArray());
        if (obstacle == "missing") File.Delete(Path.Combine(fixture.Source, "highlight10.bmp"));
        if (obstacle == "capture") inspection = inspection with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [40] = File.ReadAllBytes(fixture.Image).AsSpan(40 * 2352, 2352).ToArray() } };
        if (obstacle == "aliases") inspection = inspection with { Entries = inspection.Entries.Select(e => e.Path.Contains("~48.") ? e with { Path = e.Path.Replace("~48.", "~49."), IsoOriginalPath = e.Path.Replace("~48.", "~49.") } : e).ToArray() };
        var original = File.ReadAllBytes(fixture.Image);
        // All 49 payloads are already matched, including 48 wrong natural-order
        // saved claims. Both the missing==0 shortcut and >32 cap are exercised.
        var messages = new List<string>();
        var recovered = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection,
            fixture.SavedNatural, fixture.Source, progress: new Immediate(messages));
        Assert.Equal(obstacle is null, recovered is not null);
        Assert.Equal(original, File.ReadAllBytes(fixture.Image));
        Assert.All(fixture.SavedNatural.Values.Where(m => m.Entry.Path.Contains('~')),
            m => Assert.Equal("DICSimulator ZERO_BASED_TERMINAL_ORDINAL_FAMILY", m.MatchMethod));
        if (recovered is not null)
        {
            Assert.Equal(File.ReadAllBytes(fixture.Target), File.ReadAllBytes(recovered.VerifiedImagePath));
            Assert.EndsWith("highlight10.bmp", recovered.Matches["/HIGHLI~3.BMP"].SourcePath);
            Assert.All(recovered.Matches.Values, m => Assert.Equal("DIC whole-image hash-verified ambiguous source", m.MatchMethod));
            Assert.Contains(messages, s => s.Contains("lexical ordinary filename"));
            File.Delete(recovered.VerifiedImagePath);
        }
        Assert.Empty(Directory.GetDirectories(fixture.Root, ".dic-closed-ordinal-*"));
        Assert.Empty(Directory.GetFiles(fixture.Root, ".dic-closed-family-verified-*"));
    }

    [Fact]
    public void SavedRankLabelsRemainUntrustedWithoutFilesystemAccess()
    {
        var entry = new SkeletonContentEntry("/SWINGP~2.DFF", 30, 12, null, null);
        Assert.False(DicLogImportService.MatchedJolietPathCanBeUsed("swing_pan2.dff", entry.Path,
            DicClosedOrdinalFamilyRecoveryService.CandidateMethod, false));
        foreach (string method in new[] { "DICSimulator ZERO_BASED_TERMINAL_ORDINAL_FAMILY", "DICSimulator AFFINE_ALIAS_INDEX_FROM_PROVEN_FAMILY", "DICSimulator LEXICAL_ALIAS_RANK_FROM_PROVEN_FAMILY" })
        {
            var match = new SkeletonSourceMatch(entry, "not-an-existing-directory/file", "", false, method, null);
            Assert.True(DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(match));
            Assert.True(DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(match with { MatchMethod = method.ToLowerInvariant() }));
            Assert.False(DicLogImportService.MatchMethodProvesJolietIdentity(method));
            Assert.False(DicLogImportService.MatchedJolietPathCanBeUsed("swing_pan2.dff", entry.Path, method, false));
        }
    }

    [Fact]
    public async Task JointSearchBudgetsDeduplicateAndDoNotMaterializeWrongCrcOrOverlaps()
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-family-budget-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string baseline = Path.Combine(root, "base.bin"); File.WriteAllBytes(baseline, new byte[2352]);
            var h = await new HashCalculationService().CalculateAsync(baseline, new());
            var inspection = new SkeletonInspectionResult(baseline, "", SkeletonImageKind.Raw2352, 2352, 0, 1, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, "00000000", h.Hashes["MD5"], h.Hashes["SHA-1"]);
            var screen = new ImageCrc32Patches(2352, Convert.ToUInt32(h.Hashes["CRC32"], 16));
            var metadata = new DicJolietMetadataPreview(new(true, 0, 0, 0, "synthetic", []), [new(10, [0], [1])]);
            var empty = new DicClosedOrdinalFamilyRecoveryService.TrialContext("unchanged", []);
            var budget = new DicClosedOrdinalFamilyRecoveryService.TrialBudget();
            Assert.Null(await DicClosedOrdinalFamilyRecoveryService.TryJointAsync(inspection, baseline, metadata, [empty, empty], [empty, empty], screen, root, budget, default));
            Assert.Equal(1, budget.CrcTrials); Assert.Equal(0, budget.Materialized);
            var overlap = new DicClosedOrdinalFamilyRecoveryService.TrialContext("overlap", [new(10, [0], [2])]);
            budget = new(); Assert.Null(await DicClosedOrdinalFamilyRecoveryService.TryJointAsync(inspection, baseline, metadata, [empty], [overlap], screen, root, budget, default)); Assert.Equal(0, budget.CrcTrials);
            budget = new(); Assert.Null(await DicClosedOrdinalFamilyRecoveryService.TryJointAsync(inspection, baseline, metadata, [empty], Enumerable.Repeat(empty, 129).ToArray(), screen, root, budget, default)); Assert.Equal(0, budget.CrcTrials);
            budget = new() { CrcTrials = 1280 }; Assert.Null(await DicClosedOrdinalFamilyRecoveryService.TryJointAsync(inspection, baseline, metadata, [empty], [empty], screen, root, budget, default)); Assert.Equal(1280, budget.CrcTrials);
            var changed = new byte[2352]; changed[10] = 1; string target = Path.Combine(root, "target.bin"); File.WriteAllBytes(target, changed); var expected = await new HashCalculationService().CalculateAsync(target, new());
            inspection = inspection with { ExpectedImageCrc32 = expected.Hashes["CRC32"], ExpectedImageMd5 = expected.Hashes["MD5"], ExpectedImageSha1 = expected.Hashes["SHA-1"] };
            budget = new() { Materialized = 8 }; Assert.Null(await DicClosedOrdinalFamilyRecoveryService.TryJointAsync(inspection, baseline, metadata, [empty], [empty], screen, root, budget, default)); Assert.Equal(8, budget.Materialized);
            var megabyte = new byte[1024 * 1024]; var patches = Enumerable.Range(0, 129).Select(n => new ImageBytePatch((long)n * megabyte.Length, megabyte, megabyte)).ToArray();
            budget = new(); Assert.Null(await DicClosedOrdinalFamilyRecoveryService.TryJointAsync(inspection, baseline, new(metadata.Update, patches), [empty], [empty], screen, root, budget, default)); Assert.Equal(0, budget.CrcTrials);
            Assert.All(File.ReadAllBytes(baseline), b => Assert.Equal(0, b)); Assert.Empty(Directory.GetFiles(root, "candidate-*"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OrdinaryMatcherDoesNotClaimAnUnprovedOrdinalPolicy()
    {
        using var fixture = await Fixture.Create(1);
        var matches = await new SkeletonResurrectionService().MatchSourcesAsync(fixture.Inspection,
            fixture.Source, true, true, false);
        Assert.DoesNotContain(matches.Values, m => DicClosedOrdinalFamilyRecoveryService.IsUnverifiedOrdinalMethod(m.MatchMethod));
    }

    [Fact]
    public void CompleteModelsPreserveFullPrefixesAndRequirePreclaimReciprocity()
    {
        var targets = Enumerable.Range(1, 16).Select(n => new DicClosedOrdinalFamilyModel.Target(
            $"P/{(n < 10 ? "HIGHLI" : "HIGHL")}~{n}.BMP", 30 + n, 12)).ToArray();
        var sources = Enumerable.Range(0, 16).Select(n => new DicClosedOrdinalFamilyModel.Source($"p/highlight{n}.bmp", 12)).ToArray();
        var closed = DicClosedOrdinalFamilyModel.Evaluate(targets, sources);
        Assert.Equal(2, closed.Plans.Count); Assert.False(closed.Trusted);
        Assert.Empty(DicClosedOrdinalFamilyModel.Evaluate(targets, sources.Take(15).ToArray()).Plans);
        Assert.Empty(DicClosedOrdinalFamilyModel.Evaluate(targets.Append(new("P/HIGHLIGH.BMP", 60, 12)).ToArray(), sources.Append(new("p/anchor.bmp", 12)).ToArray()).Plans);
        var oneBased = sources.Select((s, index) => s with { Relative = $"p/highlight{index + 1}.bmp" }).ToArray();
        Assert.Equal(2, DicClosedOrdinalFamilyModel.Evaluate(targets, oneBased).Plans.Count);
        var distinctTargets = new[] { new DicClosedOrdinalFamilyModel.Target("P/SWINGC~1.DFF", 1, 12), new("P/SWINGC~2.DFF", 2, 12), new("P/SWINGP~1.DFF", 3, 12), new("P/SWINGP~2.DFF", 4, 12), new("P/SWING_~1.DFF", 5, 12) };
        var distinctSources = new[] { "swingcan0", "swingcan1", "swingpan0", "swingpan1", "swing_pan0" }.Select(s => new DicClosedOrdinalFamilyModel.Source("p/" + s + ".dff", 12)).ToArray();
        Assert.Equal(2, DicClosedOrdinalFamilyModel.Evaluate(distinctTargets, distinctSources).Families.Count);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dic-closed-family-" + Guid.NewGuid().ToString("N"));
        public string Image => Path.Combine(Root, "skeleton.bin");
        public string Target => Path.Combine(Root, "target.bin");
        public string Source => Path.Combine(Root, "files");
        public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public IReadOnlyDictionary<string, SkeletonSourceMatch> SavedNatural { get; private set; } = null!;
        public static async Task<Fixture> Create(int mode)
        {
            var fixture = new Fixture(); Directory.CreateDirectory(fixture.Source);
            const int sectors = 3000, cacheStart = 100, cacheLength = 2688 * 2048 + 523;
            byte[][] data = Enumerable.Range(0, sectors).Select(_ => new byte[2048]).ToArray();
            foreach (int lba in new[] { 16, 17 })
            {
                var descriptor = data[lba]; descriptor[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(descriptor.AsSpan(1)); descriptor[6] = 1;
                "CD-RTOS CD-BRIDGE"u8.CopyTo(descriptor.AsSpan(8)); "EASY CD CREATOR 5.0 (314)"u8.CopyTo(descriptor.AsSpan(574));
                Both(descriptor.AsSpan(80), sectors); Both(descriptor.AsSpan(132), 10); descriptor[129] = descriptor[130] = 8; descriptor[120] = descriptor[123] = descriptor[124] = descriptor[127] = 1;
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(140), (uint)(lba == 16 ? 24 : 19)); BinaryPrimitives.WriteUInt32BigEndian(descriptor.AsSpan(148), (uint)(lba == 16 ? 25 : 20));
                Record(descriptor.AsSpan(156), (uint)(lba == 16 ? 29 : 21), 4096, true, [0]);
            }
            "%/E"u8.CopyTo(data[17].AsSpan(88)); data[18][0] = 255; "CD001"u8.CopyTo(data[18].AsSpan(1)); data[18][6] = 1;
            foreach (int lba in new[] { 19, 20, 24, 25 }) { data[lba][0] = 1; if (lba is 19 or 24) { BinaryPrimitives.WriteUInt32LittleEndian(data[lba].AsSpan(2), (uint)(lba == 19 ? 21 : 29)); data[lba][6] = 1; } else { BinaryPrimitives.WriteUInt32BigEndian(data[lba].AsSpan(2), (uint)(lba == 20 ? 21 : 29)); data[lba][7] = 1; } }
            int offset = 0; void Native(uint extent, uint length, bool directory, byte[] name) { int count = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); if (offset % 2048 + count > 2048) offset = (offset / 2048 + 1) * 2048; offset += Record(data[29 + offset / 2048].AsSpan(offset % 2048), extent, length, directory, name); }
            Native(29, 4096, true, [0]); Native(29, 4096, true, [1]);
            int dot = Record(data[21], 21, 4096, true, [0]); Record(data[21].AsSpan(dot), 21, 4096, true, [1]);
            var entries = new List<SkeletonContentEntry>(); var natural = new Dictionary<string, SkeletonSourceMatch>();
            var time = new DateTimeOffset(1998, 1, 1, 0, 0, 0, TimeSpan.Zero);
            for (int n = 0; n < 48; n++)
            {
                string source = Path.Combine(fixture.Source, $"highlight{n}.bmp"); File.WriteAllBytes(source, Enumerable.Repeat((byte)(n + 1), 12).ToArray()); File.SetLastWriteTimeUtc(source, time.UtcDateTime);
                int index = n + 1; string name = $"{(index < 10 ? "HIGHLI" : "HIGHL")}~{index}.BMP";
                var entry = new SkeletonContentEntry("/" + name, (uint)(40 + n), 12, null, null, RequiresSource: true, RecordingTime: time, IsoOriginalPath: "/" + name);
                entries.Add(entry); Native(entry.ExtentLba, 12, false, Encoding.ASCII.GetBytes(name + ";1"));
                natural[entry.Path] = new(entry, source, "", false, "DICSimulator ZERO_BASED_TERMINAL_ORDINAL_FAMILY", Path.GetFileName(source));
            }
            var cache = new byte[cacheLength]; for (int n = 0; n < cache.Length; n++) cache[n] = (byte)(n * 17 + n / 2048 + 11);
            string cachePath = Path.Combine(fixture.Source, "CACHE.EXE"); File.WriteAllBytes(cachePath, cache); File.SetLastWriteTimeUtc(cachePath, time.UtcDateTime);
            var cacheEntry = new SkeletonContentEntry("/CACHE.EXE", cacheStart, cacheLength, null, null, RequiresSource: true, RecordingTime: time, IsoOriginalPath: "/CACHE.EXE"); entries.Add(cacheEntry); Native(cacheStart, cacheLength, false, "CACHE.EXE;1"u8.ToArray());
            natural[cacheEntry.Path] = new(cacheEntry, cachePath, "", false, "ISO9660 exact relative path+filename+size", "CACHE.EXE");
            byte[] image = new byte[sectors * 2352]; for (int lba = 0; lba < sectors; lba++) Put(image, lba, data[lba], mode); File.WriteAllBytes(fixture.Image, image);
            string log = Path.Combine(fixture.Root, "disc_volDesc.txt"); File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 3000\nPath Table Size: 10\nLocation of Occurrence of Path Table: 24\n========== LBA[000024, 0x00018]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 29\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            fixture.Inspection = new(fixture.Image, log, SkeletonImageKind.Raw2352, 2352, 0, sectors, entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator);
            fixture.SavedNatural = natural;
            var lexical = Directory.GetFiles(fixture.Source, "highlight*.bmp").OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).ToArray();
            var wanted = natural.ToDictionary(p => p.Key, p => p.Value);
            for (int n = 0; n < 48; n++) wanted[entries[n].Path] = wanted[entries[n].Path] with { SourcePath = lexical[n], SourceRelativePath = Path.GetFileName(lexical[n]) };
            await new SkeletonResurrectionService().ResurrectAsync(fixture.Inspection, wanted, fixture.Target, false, deferEofRecovery: true);
            var current = fixture.Inspection with { SkeletonPath = fixture.Target };
            var preview = await new DicLogImportService().PreviewMatchedJolietNamesAsync(current, wanted, fixture.Source, true);
            Assert.True(preview.Update.Updated, string.Join(" | ", preview.Update.Warnings));
            var target = File.ReadAllBytes(fixture.Target); foreach (var patch in preview.Patches) patch.Replacement.CopyTo(target, (int)patch.Offset);
            // Independent Rule5 fixture: retain bytes at the same offset from
            // the sector2688earlier, which is live ordinary CACHE.EXE data.
            int user = mode == 1 ? 16 : 24, final = cacheStart + 2688;
            Assert.Equal(11, target[42 * 2352 + user]); // Lexical highlight10; natural highlight2 would be3.
            Assert.All(target.AsSpan(final * 2352 + user + 523, 2048 - 523).ToArray(), b => Assert.Equal(0, b));
            cache.AsSpan(523, 2048 - 523).CopyTo(target.AsSpan(final * 2352 + user + 523));
            Assert.Contains(target.AsSpan(final * 2352 + user + 523, 2048 - 523).ToArray(), b => b != 0);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(final * 2352, 2352)); File.WriteAllBytes(fixture.Target, target);
            var hashes = await new HashCalculationService().CalculateAsync(fixture.Target, new());
            fixture.Inspection = fixture.Inspection with { ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"] };
            return fixture;
        }
        private static void Both(Span<byte> target, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(target, value); BinaryPrimitives.WriteUInt32BigEndian(target[4..], value); }
        private static int Record(Span<byte> output, uint extent, uint length, bool directory, byte[] name) { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var r = output[..n]; r.Clear(); r[0] = (byte)n; Both(r[2..], extent); Both(r[10..], length); r[18] = 98; r[19] = r[20] = r[28] = r[31] = 1; r[25] = directory ? (byte)2 : (byte)0; r[32] = (byte)name.Length; name.CopyTo(r[33..]); return n; }
        private static void Put(byte[] image, int lba, byte[] payload, int mode) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payload, image.AsSpan(lba * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352)); }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private sealed class Immediate(List<string> messages) : IProgress<string> { public void Report(string value) => messages.Add(value); }
}
