using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicForwardIsoAliasRecoveryTests
{
    [Theory]
    [InlineData(1, false, false)] [InlineData(2, false, false)]
    [InlineData(1, true, false)] [InlineData(2, true, false)]
    [InlineData(1, true, true)] [InlineData(2, false, true)]
    public async Task RecoveryOnlyClosureUsesIndependentAnchorsAndEveryHash(int mode, bool anchored, bool wrongSha)
    {
        using var f = new Fixture(mode, nonphysicalRoot: true, anchoredRoot: anchored);
        var messages = new List<string>();
        var result = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(
            wrongSha ? f.Inspection with { ExpectedImageSha1 = new string('0', 40) } : f.Inspection,
            f.Baseline, f.Source, progress: new Inline(messages.Add));
        Assert.Contains(messages, m => m.Contains("metadata-role candidate: True"));
        if (wrongSha) Assert.Null(result);
        else { Assert.NotNull(result); Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result!.VerifiedImagePath)); File.Delete(result.VerifiedImagePath); }
    }

    [Theory] [InlineData(1, false)] [InlineData(2, false)] [InlineData(1, true)] [InlineData(2, true)]
    public async Task SamePhysicalAssignmentsStillNeedIdentityProofUnlessAlreadyProven(int mode, bool proven)
    {
        using var f = new Fixture(mode); f.UseCorrectAssignments(proven);
        var result = await new DicForwardIsoAliasRecoveryService().TryRecoverAsync(f.Inspection, f.Baseline, f.Source);
        if (proven) Assert.Null(result);
        else { Assert.NotNull(result); Assert.All(result!.Matches.Values, m => Assert.True(DicLogImportService.MatchMethodProvesJolietIdentity(m.MatchMethod))); File.Delete(result.VerifiedImagePath); }
    }

    [Theory] [InlineData(1)] [InlineData(2)]
    public async Task PhysicalOrderRelaxationCannotAnchorIndistinguishableLongNames(int mode)
    {
        using var f = new Fixture(mode, nonphysicalRoot: true, unanchoredNonphysical: true);
        Assert.Null(await new DicForwardIsoAliasRecoveryService().TryRecoverAsync(f.Inspection, f.Baseline, f.Source));
    }
    [Theory]
    [InlineData(1, false)] [InlineData(2, false)]
    [InlineData(1, true)] [InlineData(2, true)]
    public async Task ClosedLiteralDirectoryCollisionUsesCompleteTreeAndEveryTargetHash(int mode, bool wrongSha1)
    {
        using var f = new Fixture(mode, literalDirectoryCollision: true);
        var inspection = wrongSha1 ? f.Inspection with { ExpectedImageSha1 = new string('0', 40) } : f.Inspection;
        var result = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection, f.Baseline, f.Source);
        if (wrongSha1) Assert.Null(result);
        else
        {
            Assert.NotNull(result);
            Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result!.VerifiedImagePath));
            Assert.Contains(result.Matches.Values, m => m.SourceRelativePath!.StartsWith("Zoo Folder/", StringComparison.Ordinal));
            File.Delete(result.VerifiedImagePath);
        }
    }
    [Theory]
    [InlineData(1, false)] [InlineData(2, false)]
    [InlineData(1, true)] [InlineData(2, true)]
    public async Task UnicodeFileLeafUsesAsciiAliasProjectionAndStrongHashGate(int mode, bool wrongMd5)
    {
        using var f = new Fixture(mode, unicodeFileLeaf: true);
        var inspection = wrongMd5 ? f.Inspection with { ExpectedImageMd5 = new string('0', 32) } : f.Inspection;
        var result = await new DicForwardIsoAliasRecoveryService().TryRecoverAsync(inspection, f.Baseline, f.Source);
        if (wrongMd5) Assert.Null(result);
        else
        {
            Assert.NotNull(result);
            Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result!.VerifiedImagePath));
            Assert.Equal("Справка.txt", result.Matches["/_______.TXT"].SourceRelativePath);
            File.Delete(result.VerifiedImagePath);
        }
    }
    [Theory]
    [InlineData(1, null)] [InlineData(2, null)]
    [InlineData(1, "md5")] [InlineData(2, "sha1")]
    [InlineData(1, "missing-file")] [InlineData(2, "extra-file")]
    [InlineData(1, "empty-folder")] [InlineData(2, "projection-collision")]
    [InlineData(1, "depth")] [InlineData(2, "time")]
    [InlineData(1, "table-log")] [InlineData(2, "svd-log")]
    [InlineData(1, "capture")] [InlineData(2, "partial-live")]
    [InlineData(1, "partial-slack")] [InlineData(2, "zero-recipe")]
    [InlineData(1, "fill-recipe")] [InlineData(2, "source-sha")]
    [InlineData(1, "mutate")] [InlineData(2, "nohash")]
    [InlineData(1, "file-dir-collision")] [InlineData(2, "nonascii-folder")]
    public async Task CompleteForwardModelAndSensitiveDepthFirstMetadataAreHashGated(int mode, string? obstacle)
    {
        using var f = new Fixture(mode); var inspection = f.Inspection;
        if (obstacle is null) await f.AssertSensitiveBreadthFirstIsWrong();
        if (obstacle == "md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
        if (obstacle == "sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
        if (obstacle == "nohash") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (obstacle == "missing-file") File.Delete(f.SourceFile("Sample010.pcm"));
        if (obstacle == "extra-file") File.WriteAllBytes(Path.Combine(f.Source, "extra.bin"), [1]);
        if (obstacle == "empty-folder") Directory.Delete(Path.Combine(f.Source, "Empty Place"));
        if (obstacle == "projection-collision") Directory.Move(Path.Combine(f.Source, "Empty Place"), Path.Combine(f.Source, "Zoo_FoldExtra"));
        if (obstacle == "depth") Directory.Move(Path.Combine(f.Source, "Empty Place"), Path.Combine(f.Source, "lower", "Empty Place"));
        if (obstacle == "file-dir-collision") File.Move(f.SourceFile("Sample001.pcm"), f.SourceFile("Nest."));
        if (obstacle == "nonascii-folder") Directory.Move(Path.Combine(f.Source, "Empty Place"), Path.Combine(f.Source, "Ä place"));
        if (obstacle == "time") File.SetLastWriteTimeUtc(f.SourceFile("Sample010.pcm"), f.Time.UtcDateTime.AddSeconds(1));
        if (obstacle == "table-log") f.MutatePayload(26, p => p[10] ^= 1);
        if (obstacle == "svd-log") f.MutatePayload(17, p => Both(p.AsSpan(158), 31));
        if (obstacle == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 37 } };
        if (obstacle is "partial-live" or "partial-slack")
        {
            int index = obstacle == "partial-live" ? 0 : 16; f.PartialCapture(80, index, 199);
            var known = DicLogImportService.ReadFillEvidence(inspection, default)[80]; Assert.True(known.Known[index]); Assert.Equal(199, known.Data[index]); Assert.True(known.Known.Count(k => k) < 2048);
        }
        if (obstacle == "zero-recipe") inspection = inspection with { DicExactZeroSectorLbas = new HashSet<long> { 80 } };
        if (obstacle == "fill-recipe") inspection = inspection with { DicFill55ExceptHeaderLbas = new HashSet<long> { 80 } };
        if (obstacle == "source-sha") inspection = inspection with { Entries = inspection.Entries.Select(e => e.ExtentLba == 80 ? e with { Sha1 = new string('0', 40) } : e).ToArray() };
        var original = File.ReadAllBytes(f.Image); string old = string.Join('|', f.Baseline.Select(p => p.Key + "=" + p.Value.SourcePath)); bool mutated = false;
        var messages = new List<string>();
        var progress = new Inline(message =>
        {
            messages.Add(message);
            if (obstacle == "mutate" && message.Contains("Revalidating the complete"))
            { File.WriteAllBytes(f.SourceFile("Sample003.pcm"), Enumerable.Repeat((byte)201, 12).ToArray()); File.SetLastWriteTimeUtc(f.SourceFile("Sample003.pcm"), f.Time.UtcDateTime); mutated = true; }
        });
        var result = await new DicForwardIsoAliasRecoveryService().TryRecoverAsync(inspection, f.Baseline, f.Source, progress);
        Assert.True(obstacle is null ? result is not null : result is null, string.Join(" | ", messages));
        Assert.Equal(original, File.ReadAllBytes(f.Image)); Assert.Equal(old, string.Join('|', f.Baseline.Select(p => p.Key + "=" + p.Value.SourcePath)));
        if (obstacle == "mutate") Assert.True(mutated);
        if (result is not null)
        {
            Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result.VerifiedImagePath));
            Assert.EndsWith("Sample003.pcm", result.Matches["/ZOO_FOLD/SAMPLE03.PCM"].SourcePath);
            Assert.All(result.Matches.Values, m => Assert.Equal("DIC whole-image hash-verified ambiguous source", m.MatchMethod));
            File.Delete(result.VerifiedImagePath);
        }
        Assert.Empty(Directory.GetDirectories(f.Root, ".dic-forward-alias-*")); Assert.Empty(Directory.GetFiles(f.Root, ".dic-forward-verified-*"));
    }

    [Theory] [InlineData(1, "one-missing")] [InlineData(2, "one-missing")] [InlineData(1, "all-weak")] [InlineData(2, "all-missing")] [InlineData(1, "wrong-parent-seeds")] [InlineData(2, "fake-literal-relative")]
    public async Task SharedEarlyRouteRevisesEarlierWeakClaimAndMissingAlias(int mode, string state)
    {
        using var f = new Fixture(mode);
        if (state is "all-weak" or "fake-literal-relative")
        {
            var entry = f.Inspection.Entries.Single(e => e.Path == "/ZOO_FOLD/SAMPLE01.PCM");
            f.Baseline[entry.Path] = new(entry, f.SourceFile("Sample010.pcm"), "", false, "Joliet path -> DIC primary ISO9660 record + exact size", "Zoo Folder/Sample010.pcm");
            Assert.Equal(f.Inspection.Entries.Count, f.Baseline.Count);
        }
        if (state == "all-missing") { f.Baseline.Clear(); Assert.True(f.Inspection.Entries.Count > 32); }
        if (state == "wrong-parent-seeds") foreach (string key in f.Baseline.Keys.ToArray()) f.Baseline[key] = f.Baseline[key] with { SourceRelativePath = "wrong-folder/" + Path.GetFileName(f.Baseline[key].SourcePath), MatchMethod = "DICSimulator AFFINE_ALIAS_INDEX_FROM_PROVEN_FAMILY" };
        if (state == "fake-literal-relative") foreach (string key in f.Baseline.Keys.ToArray()) f.Baseline[key] = f.Baseline[key] with { SourceRelativePath = key.Trim('/') };
        var result = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(f.Inspection, f.Baseline, f.Source);
        Assert.NotNull(result); Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result!.VerifiedImagePath)); File.Delete(result.VerifiedImagePath);
    }

    [Fact]
    public void AllocatorUsesCompletePreclaimOccupancyAndDecimalWidthGrowth()
    {
        var names = Enumerable.Range(1, 38).Select(n => $"Sample{n:D3}.pcm").ToArray();
        var aliases = DicForwardIsoAliasRecoveryService.AllocateFileAliases(names)!;
        Assert.Equal("SAMPLE00.PCM", aliases[0]); Assert.Equal("SAMPLE03.PCM", aliases[2]); Assert.Equal("SAMPLE01.PCM", aliases[9]); Assert.Equal("SAMPLE10.PCM", aliases[10]); Assert.Equal("SAMPLE30.PCM", aliases[30]);
        Assert.Equal(38, aliases.Distinct().Count()); Assert.Equal("LONG_NAM", DicForwardIsoAliasRecoveryService.ProjectComponent("Long name", 8));
        Assert.Equal("TRAILING", DicForwardIsoAliasRecoveryService.AllocateFileAliases(["Trailing "])![0]);
        Assert.Equal("END_", DicForwardIsoAliasRecoveryService.AllocateFileAliases(["End "])![0]);
        Assert.False(DicLogImportService.MatchMethodTrustsRelativePath(DicForwardIsoAliasRecoveryService.CandidateMethod));
        Assert.False(DicLogImportService.MatchMethodProvesJolietIdentity(DicForwardIsoAliasRecoveryService.CandidateMethod));
    }

    [Theory] [InlineData(1)] [InlineData(2)]
    public void CombinedContextsPreservePartialKnownSlackLivePrefixesAndRawFraming(int mode)
    {
        var payload = new byte[2048]; payload[16] = 199; var original = new byte[2352];
        if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(80, payload, original); else SkeletonResurrectionService.BuildMode2Form1Sector(80, payload, 0, 0, 8, 0, original);
        int user = mode == 1 ? 16 : 24; var mask = new bool[2048]; mask[16] = true;
        var evidence = new Dictionary<long, (byte[] Data, bool[] Known)> { [80] = (payload, mask) };
        ImageBytePatch Change(int position, byte value) { var after = (byte[])original.Clone(); after[position] = value; SkeletonResurrectionService.RebuildForm1ProtectionFields(after); return new(80L * 2352, original, after); }
        var knownSlack = Change(user + 16, 198); var unknownSlack = Change(user + 17, 198); var live = Change(user, 198); var header = Change(12, 1);
        Assert.False(DicForwardIsoAliasRecoveryService.PreservesContextBytes([knownSlack], evidence, [(80u, 12L)]));
        Assert.True(DicForwardIsoAliasRecoveryService.PreservesContextBytes([unknownSlack], evidence, [(80u, 12L)]));
        Assert.False(DicForwardIsoAliasRecoveryService.PreservesContextBytes([live], evidence, [(80u, 12L)]));
        Assert.False(DicForwardIsoAliasRecoveryService.PreservesContextBytes([header], evidence, [(80u, 12L)]));
        if (mode == 2) Assert.False(DicForwardIsoAliasRecoveryService.PreservesContextBytes([Change(16, 1)], evidence, [(80u, 12L)]));
        Assert.False(DicForwardIsoAliasRecoveryService.ContextsAvoidMetadata([unknownSlack], new HashSet<long> { 80 }, new HashSet<long>(), new HashSet<long>()));
        Assert.False(DicForwardIsoAliasRecoveryService.ContextsAvoidMetadata([unknownSlack], new HashSet<long>(), new HashSet<long> { 80 }, new HashSet<long>()));
        Assert.False(DicForwardIsoAliasRecoveryService.ContextsAvoidMetadata([unknownSlack], new HashSet<long>(), new HashSet<long>(), new HashSet<long> { 80 }));
        Assert.True(DicForwardIsoAliasRecoveryService.ContextsAvoidMetadata([unknownSlack], new HashSet<long> { 37 }, new HashSet<long> { 26 }, new HashSet<long> { 17 }));
    }

    [Theory] [InlineData("file-time")] [InlineData("file-size")] [InlineData("padding")] [InlineData("system-use")] [InlineData("directory-size")]
    public void RecordMultisetGuardAllowsOnlyDirectoryExtentBytes(string fault)
    {
        byte[] Body(bool reversed)
        {
            var bytes = new byte[2048]; int p = Record(bytes, 30, 2048, true, [0]); p += Record(bytes.AsSpan(p), 30, 2048, true, [1]);
            var a = new byte[64]; int size = Record(a, 40, 2048, true, Encoding.BigEndianUnicode.GetBytes("Child")); a = a[..size];
            var b = new byte[64]; size = Record(b, 80, 12, false, Encoding.BigEndianUnicode.GetBytes("File;1")); b = b[..(size + 2)]; b[0] += 2; b[^2] = 7; b[^1] = 9;
            foreach (var r in reversed ? new[] { b, a } : new[] { a, b }) { r.CopyTo(bytes, p); p += r.Length; } return bytes;
        }
        var before = Body(false); var after = Body(true); Both(after.AsSpan(2), 31); Both(after.AsSpan(36), 31);
        Assert.True(DicForwardIsoAliasRecoveryService.SameLogicalRecordBody(before, after));
        int file = 68; int directory = file + after[file];
        switch (fault) { case "file-time": after[file + 18]++; break; case "file-size": Both(after.AsSpan(file + 10), 13); break; case "padding": after[file + 33 + after[file + 32]] = 1; break; case "system-use": after[file + after[file] - 1] ^= 1; break; case "directory-size": Both(after.AsSpan(directory + 10), 4096); break; }
        Assert.False(DicForwardIsoAliasRecoveryService.SameLogicalRecordBody(before, after));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task RootAndAncestorReparsePointsCannotSupplyCandidateNames(bool ancestor)
    {
        using var f = new Fixture(1); string link = f.Root + "-link";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                string Quote(string value) => "'" + value.Replace("'", "''") + "'";
                var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "New-Item -ItemType Junction -Path " + Quote(link) + " -Target " + Quote(ancestor ? f.Root : f.Source) + " | Out-Null" }) start.ArgumentList.Add(arg);
                using var process = System.Diagnostics.Process.Start(start)!; var error = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync(); Assert.True(process.ExitCode == 0, await error);
            }
            else Directory.CreateSymbolicLink(link, ancestor ? f.Root : f.Source);
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            var result = await new DicForwardIsoAliasRecoveryService().TryRecoverAsync(f.Inspection, f.Baseline, ancestor ? Path.Combine(link, "files") : link);
            Assert.Null(result);
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }
    }

    [Fact]
    public async Task CancellationDoesNotChangeOriginalImageOrMatches()
    {
        using var f = new Fixture(2); var original = File.ReadAllBytes(f.Image); using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicForwardIsoAliasRecoveryService().TryRecoverAsync(f.Inspection, f.Baseline, f.Source,
            new Inline(s => { if (s.Contains("Complete native/ordinary")) stop.Cancel(); }), stop.Token));
        Assert.Equal(original, File.ReadAllBytes(f.Image)); Assert.Empty(Directory.GetDirectories(f.Root, ".dic-forward-alias-*"));
    }

    [Theory]
    [InlineData(1, false)] [InlineData(2, false)]
    [InlineData(1, true)] [InlineData(2, true)]
    public async Task LargeSourceHashAndLateCapturedBytesBothRemainAuthoritative(int mode, bool contradictCapture)
    {
        const int length = 1024 * 1024 + 37;
        using var f = new Fixture(mode, length);
        string source = f.SourceFile("Sample001.pcm");
        string expectedSha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(source)));
        var inspection = f.Inspection with { Entries = f.Inspection.Entries.Select(e => e.ExtentLba == 80 ? e with { Sha1 = expectedSha1 } : e).ToArray() };
        int lastLba = 80 + (length - 1) / 2048;
        // The known byte is in the final source sector, reached only by seeking
        // back after both SHA256 stamping and the native SHA1 veto consumed EOF.
        f.PartialCapture(lastLba, 17, contradictCapture ? (byte)2 : (byte)1, 37);
        var evidence = DicLogImportService.ReadFillEvidence(inspection, default)[lastLba];
        Assert.True(evidence.Known[17]); Assert.True(evidence.Known.Count(value => value) < 2048);
        byte[] original = File.ReadAllBytes(f.Image);
        var messages = new List<string>();
        var result = await new DicForwardIsoAliasRecoveryService().TryRecoverAsync(inspection, f.Baseline, f.Source, new Inline(messages.Add));
        Assert.Equal(original, File.ReadAllBytes(f.Image));
        if (contradictCapture)
        {
            Assert.Null(result);
            Assert.Contains(messages, message => message.Contains("disagrees with native hashes or captured bytes"));
            Assert.DoesNotContain(messages, message => message.Contains("testing one unverified source model"));
        }
        else
        {
            Assert.NotNull(result);
            Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result!.VerifiedImagePath));
            Assert.Contains(messages, message => message.Contains("Revalidating the complete ordinary source tree"));
            File.Delete(result.VerifiedImagePath);
        }
        // The async source handle must be released on either outcome.
        using (new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Empty(Directory.GetDirectories(f.Root, ".dic-forward-alias-*"));
    }

    [Fact]
    public void EofAllocationBudgetIsCheckedFromGeometryBeforeLargePreviewArrays()
    {
        var rule = new EofSlackRule("test", "test", "", "", "*", 1, "test", EofSlackApplyMode.HashTrial);
        var entries = Enumerable.Range(0, 100000).Select(n => new SkeletonContentEntry("/" + n, (uint)(n + 2), 12, null, null)).ToArray();
        Assert.True(DicForwardIsoAliasRecoveryService.MaximumEofPatchBytes([rule], entries, false) > DicClosedOrdinalFamilyRecoveryService.MaxPatchBytes);
        Assert.Equal(0, DicForwardIsoAliasRecoveryService.MaximumEofPatchBytes([rule with { RequireSameFileSource = true }], entries, false));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dic-forward-fixture-" + Guid.NewGuid().ToString("N"));
        public string Source => Path.Combine(Root, "files"); public string Image => Path.Combine(Root, "skeleton.bin"); public string Target => Path.Combine(Root, "target.bin");
        public DateTimeOffset Time { get; } = new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public SkeletonInspectionResult Inspection { get; private set; }
        public Dictionary<string, SkeletonSourceMatch> Baseline { get; } = new(StringComparer.OrdinalIgnoreCase);
        private readonly int mode; private readonly string main; private readonly Dictionary<string, SkeletonSourceMatch> wanted = new(StringComparer.OrdinalIgnoreCase);
        private readonly (string Primary, string Source, ushort Parent)[] dirs =
        [("", "", 1), ("EMPTY_PL", "Empty Place", 1), ("LOWER", "lower", 1), ("ZOO_FOLD", "Zoo Folder", 1), ("ZOO_FOLD/NEST", "Zoo Folder/Nest", 4), ("ZOO_FOLD/NEST/EMPTY", "Zoo Folder/Nest/Empty", 5)];
        public string SourceFile(string leaf) => Path.Combine(Source, "Zoo Folder", DiscExtractionHostNames.Encode(leaf));
        public Fixture(int mode, int firstPayloadLength = 12, bool literalDirectoryCollision = false, bool unicodeFileLeaf = false,
            bool nonphysicalRoot = false, bool anchoredRoot = false, bool unanchoredNonphysical = false)
        {
            if (literalDirectoryCollision) dirs = [("", "", 1), ("ZOO_FOLD", "ZOO_FOLD", 1), ("LOWER", "lower", 1), ("ZOO_FOL2", "Zoo Folder", 1), ("ZOO_FOL2/NEST", "Zoo Folder/Nest", 4), ("ZOO_FOL2/NEST/EMPTY", "Zoo Folder/Nest/Empty", 5)];
            this.mode = mode; Directory.CreateDirectory(Source); foreach (var d in dirs.Skip(1)) Directory.CreateDirectory(Path.Combine(Source, d.Source.Replace('/', Path.DirectorySeparatorChar)));
            int extraSectors = (firstPayloadLength + 2047) / 2048 - 1, sectorCount = 200 + extraSectors;
            byte[][] native = Enumerable.Range(0, sectorCount).Select(_ => new byte[2048]).ToArray();
            uint primaryLength = Table(native[26], dirs.Select((d, n) => (d.Primary, (uint)(20 + n), d.Parent)).ToArray(), false, false);
            Table(native[27], dirs.Select((d, n) => (d.Primary, (uint)(20 + n), d.Parent)).ToArray(), true, false);
            // Target numbering is sensitive BFS; allocation is sensitive DFS.
            string emptySource = literalDirectoryCollision ? "ZOO_FOLD" : "Empty Place";
            string[] order = ["", emptySource, "Zoo Folder", "lower", "Zoo Folder/Nest", "Zoo Folder/Nest/Empty"];
            var extents = new Dictionary<string, uint> { [""] = 30, [emptySource] = 31, ["Zoo Folder"] = 32, ["Zoo Folder/Nest"] = 34, ["Zoo Folder/Nest/Empty"] = 35, ["lower"] = 36 };
            var lengths = dirs.ToDictionary(d => d.Source, d => d.Source == "Zoo Folder" ? 4096u : 2048u, StringComparer.Ordinal);
            var numbering = order.Select((p, n) => (p, n)).ToDictionary(p => p.p, p => checked((ushort)(p.n + 1)), StringComparer.Ordinal);
            var sourceTable = order.Select(p => (p, extents[p], p == "" ? (ushort)1 : numbering[Parent(p)])).ToArray();
            var target = native.Select(b => (byte[])b.Clone()).ToArray();
            uint supplementaryLength = Table(target[37], sourceTable, false, true); Table(target[38], sourceTable, true, true);
            foreach (int lba in new[] { 16, 17 })
            {
                var p = native[lba]; p[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1; Both(p.AsSpan(80), (uint)sectorCount); Both(p.AsSpan(132), lba == 16 ? primaryLength : supplementaryLength);
                p[120] = p[123] = p[124] = p[127] = 1; p[129] = p[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(140), (uint)(lba == 16 ? 26 : 37)); BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(148), (uint)(lba == 16 ? 27 : 38));
                Record(p.AsSpan(156), (uint)(lba == 16 ? 20 : 30), 2048, true, [0]);
            }
            "%/E"u8.CopyTo(native[17].AsSpan(88)); native[18][0] = 255; "CD001"u8.CopyTo(native[18].AsSpan(1)); native[18][6] = 1;
            var fileFacts = new List<(string Primary, string Relative, uint Lba, byte[] Data)>();
            var names = Enumerable.Range(1, 38).Select(n => $"Sample{n:D3}.pcm").ToArray();
            // Independent allocator fixture: first unused8.3 then decimal2...
            // The expected aliases are explicitly listed, not read from service.
            string[] aliases = ["SAMPLE00", "SAMPLE02", "SAMPLE03", "SAMPLE04", "SAMPLE05", "SAMPLE06", "SAMPLE07", "SAMPLE08", "SAMPLE09", "SAMPLE01", .. Enumerable.Range(10, 28).Select(n => "SAMPLE" + n)];
            string nativeFolder = literalDirectoryCollision ? "ZOO_FOL2/" : "ZOO_FOLD/";
            for (int n = 0; n < 38; n++) fileFacts.Add((nativeFolder + aliases[n] + ".PCM", "Zoo Folder/" + names[n], (uint)(80 + n + (n == 0 ? 0 : extraSectors)), Enumerable.Repeat((byte)(n + 1), n == 0 ? firstPayloadLength : 12).ToArray()));
            if (unanchoredNonphysical)
            { var first = fileFacts[0]; var second = fileFacts[1]; fileFacts[0] = first with { Lba = second.Lba }; fileFacts[1] = second with { Lba = first.Lba }; }
            if (anchoredRoot)
            {
                fileFacts.Add(("ANCHORLO.BIN", "ANCHORLO.BIN", (uint)(150 + extraSectors), [9, 8, 7]));
                fileFacts.Add(("ANCHORL2.BIN", "AnchorLong.bin", (uint)(149 + extraSectors), [9, 8, 7]));
            }
            else
            {
                fileFacts.Add((unicodeFileLeaf ? "_______.TXT" : nonphysicalRoot ? "ANCHORLO.BIN" : "ANCHOR.BIN", unicodeFileLeaf ? "Справка.txt" : nonphysicalRoot ? "AnchorLong.bin" : "Anchor.bin", (uint)(150 + extraSectors), [9, 8, 7]));
                fileFacts.Add(("OTHER.BIN", "Other.bin", (uint)(149 + extraSectors), [6, 5, 4, 3]));
            }
            fileFacts.Add((nativeFolder + "END_", "Zoo Folder/End ", 79, Enumerable.Repeat((byte)63, 12).ToArray()));
            var entries = new List<SkeletonContentEntry>();
            foreach (var file in fileFacts)
            {
                string path = Path.Combine(Source, Path.Combine(file.Relative.Split('/').Select(DiscExtractionHostNames.Encode).ToArray())); File.WriteAllBytes(path, file.Data); File.SetLastWriteTimeUtc(path, Time.UtcDateTime);
                var e = new SkeletonContentEntry("/" + file.Primary, file.Lba, file.Data.Length, null, null, RequiresSource: true, RecordingTime: Time, IsoOriginalPath: "/" + file.Primary); entries.Add(e);
                Baseline[e.Path] = new(e, path, "", false, "Joliet path -> DIC primary ISO9660 record + exact size", file.Relative);
                wanted[e.Path] = Baseline[e.Path];
            }
            Baseline["/" + nativeFolder + "SAMPLE03.PCM"] = Baseline["/" + nativeFolder + "SAMPLE03.PCM"] with { SourcePath = SourceFile("Sample031.pcm"), SourceRelativePath = "Zoo Folder/Sample031.pcm" };
            Baseline.Remove("/" + nativeFolder + "SAMPLE01.PCM");
            for (int n = 0; n < dirs.Length; n++)
            {
                int position = 0; var d = dirs[n]; uint extent = (uint)(20 + n), parent = (uint)(20 + d.Parent - 1);
                Add(native, extent, ref position, extent, 2048, true, [0]); Add(native, extent, ref position, parent, 2048, true, [1]);
                foreach (var child in dirs.Select((v, i) => (v, i)).Where(c => c.i != 0 && c.v.Parent == n + 1)) Add(native, extent, ref position, (uint)(20 + child.i), 2048, true, Encoding.ASCII.GetBytes(Leaf(child.v.Primary)));
                foreach (var file in fileFacts.Where(f => Parent(f.Primary) == d.Primary)) Add(native, extent, ref position, file.Lba, (uint)file.Data.Length, false, Encoding.ASCII.GetBytes(Leaf(file.Primary) + ";1"));
            }
            for (int n = 16; n <= 27; n++) target[n] = (byte[])native[n].Clone();
            foreach (var d in dirs)
            {
                int position = 0; uint extent = extents[d.Source]; Add(target, extent, ref position, extent, lengths[d.Source], true, [0]); Add(target, extent, ref position, extents[Parent(d.Source)], lengths[Parent(d.Source)], true, [1]);
                var children = dirs.Where(c => c.Source != "" && Parent(c.Source) == d.Source).Select(c => (Name: Leaf(c.Source), Extent: extents[c.Source], Length: lengths[c.Source], Directory: true));
                var files = fileFacts.Where(f => Parent(f.Relative) == d.Source).Select(f => (Name: Leaf(f.Relative), Extent: f.Lba, Length: (uint)f.Data.Length, Directory: false));
                foreach (var item in children.Concat(files).OrderBy(c => c.Name, StringComparer.Ordinal)) Add(target, extent, ref position, item.Extent, item.Length, item.Directory, Encoding.BigEndianUnicode.GetBytes(item.Name + (item.Directory ? "" : ";1")));
            }
            foreach (var file in fileFacts)
                for (int offset = 0; offset < file.Data.Length; offset += 2048)
                    file.Data.AsSpan(offset, Math.Min(2048, file.Data.Length - offset)).CopyTo(target[file.Lba + offset / 2048]);
            File.WriteAllBytes(Image, Raw(native)); File.WriteAllBytes(Target, Raw(target));
            string vol = Path.Combine(Root, "disc_volDesc.txt"); main = Path.Combine(Root, "disc_mainInfo.txt");
            var log = new StringBuilder($"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: {sectorCount}\nPath Table Size: {primaryLength}\nLocation of Occurrence of Path Table: 26\n========== LBA[000026, 0x0001a]: Path Table Record ==========\n");
            foreach (var d in dirs.Select((d, n) => (d, n))) { string name = d.n == 0 ? "\0" : Leaf(d.d.Primary); log.Append($"Length of Directory Identifier: {name.Length}\nPosition of Extent: {20 + d.n}\nNumber of Upper Directory: {d.d.Parent}\nDirectory Identifier: {name}\n\n"); }
            File.WriteAllText(vol, log.ToString()); var captured = new StringBuilder("========== Check Volume Descriptor ==========\n"); foreach (int lba in Enumerable.Range(16, 12)) Dump(captured, lba, native[lba]); File.WriteAllText(main, captured.ToString());
            var h = new HashCalculationService().CalculateAsync(Target, new()).GetAwaiter().GetResult();
            Inspection = new(Image, vol, SkeletonImageKind.Raw2352, 2352, 0, sectorCount, entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator, h.Hashes["CRC32"], h.Hashes["MD5"], h.Hashes["SHA-1"], [main]);
        }
        public async Task AssertSensitiveBreadthFirstIsWrong()
        {
            string baseline = Path.Combine(Root, "fixture-control.bin"); await new SkeletonResurrectionService().ResurrectAsync(Inspection, wanted, baseline, false, deferEofRecovery: true);
            var view = Inspection with { SkeletonPath = baseline }; var wrong = await new DicLogImportService().PreviewMatchedJolietVariationAsync(view, wanted, Source, true,
                new(DumpToolbox.Core.Mastering.JolietRecordOrdering.CaseSensitiveUcs2Identifier, DumpToolbox.Core.Mastering.JolietPathTableOrdering.CaseSensitiveUcs2Identifier, true,
                    DumpToolbox.Core.Mastering.JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: false, DirectoryAllocation: JolietDirectoryAllocation.ContiguousPathTable));
            Assert.True(wrong.Update.Updated, string.Join(" | ", wrong.Update.Warnings)); var hashes = await new HashCalculationService().CalculateAsync(baseline, new(Crc32: true, Md5: false, Sha1: false));
            Assert.NotEqual(Inspection.ExpectedImageCrc32, new ImageCrc32Patches(hashes.FileLength, Convert.ToUInt32(hashes.Hashes["CRC32"], 16)).Calculate(wrong.Patches).ToString("x8"));
        }
        public void UseCorrectAssignments(bool proven)
        {
            Baseline.Clear(); foreach (var pair in wanted) Baseline[pair.Key] = pair.Value with
                { MatchMethod = proven ? "DIC whole-image hash-verified ambiguous source" : "DIC complete source candidate; unverified" };
        }
        public void PartialCapture(int lba, int index, byte value, int prefixLength = 12)
        {
            var payload = new byte[2048]; Array.Fill(payload, (byte)1, 0, prefixLength); payload[index] = value;
            var raw = new byte[2352]; if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payload, raw); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, raw);
            CdPregapScrambleService.ScrambleSectorInPlace(raw); int prefix = (mode == 1 ? 16 : 24) + 32; var shifted = new byte[2352]; raw.AsSpan(0, prefix).CopyTo(shifted.AsSpan(2352 - prefix));
            var log = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"); Dump(log, lba, shifted); File.AppendAllText(main, log.ToString());
        }
        public void MutatePayload(int lba, Action<byte[]> mutate) { byte[] image = File.ReadAllBytes(Image); int user = mode == 1 ? 16 : 24; var p = image.AsSpan(lba * 2352 + user, 2048).ToArray(); mutate(p); p.CopyTo(image, lba * 2352 + user); SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(lba * 2352, 2352)); File.WriteAllBytes(Image, image); }
        private byte[] Raw(byte[][] payloads) { var output = new byte[payloads.Length * 2352]; for (int lba = 0; lba < payloads.Length; lba++) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payloads[lba], output.AsSpan(lba * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payloads[lba], 0, 0, 8, 0, output.AsSpan(lba * 2352, 2352)); } return output; }
        private static uint Table(byte[] target, (string Path, uint Extent, ushort Parent)[] rows, bool big, bool unicode) { int p = 0; foreach (var row in rows) { var id = row.Path == "" ? new byte[] { 0 } : (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetBytes(Leaf(row.Path)); target[p] = (byte)id.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(target.AsSpan(p + 2), row.Extent); BinaryPrimitives.WriteUInt16BigEndian(target.AsSpan(p + 6), row.Parent); } else { BinaryPrimitives.WriteUInt32LittleEndian(target.AsSpan(p + 2), row.Extent); BinaryPrimitives.WriteUInt16LittleEndian(target.AsSpan(p + 6), row.Parent); } id.CopyTo(target, p + 8); p += 8 + id.Length + (id.Length & 1); } return (uint)p; }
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
