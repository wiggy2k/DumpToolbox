using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicHexAliasIdentityTests
{
    [Theory]
    [InlineData("AlphaDetail.dat", "ALPHA~7C.DAT", true)]
    [InlineData("AlphaGeneral.dat", "ALPHA~97.DAT", true)]
    [InlineData("AlphaGeneral.dat", "ALPH~170.DAT", true)]
    [InlineData("AlphaGeneral.dat", "ALPHA~7G.DAT", false)]
    [InlineData("AlphaGeneral.dat", "ALPHA~170.DAT", false)]
    [InlineData("OtherGeneral.dat", "ALPHA~7C.DAT", false)]
    [InlineData("AlphaGeneral.dat", "ALPHA~7C.BIN", false)]
    [InlineData("Dir/AlphaGeneral.dat", "ALPHA~7C.DAT", false)]
    public void HexAliasCompatibilityIsBoundedAndDoesNotProveAPath(string source, string primary, bool expected)
    {
        Assert.Equal(expected, SkeletonResurrectionService.HashTrialHexTildeLeafCompatible(source, primary));
        if (primary == "ALPHA~7C.DAT")
            Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(source, primary));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClaimedSiblingCannotManufactureAParentTimestampSingleton(bool reverse)
    {
        using var fixture = new Fixture();
        var first = fixture.Entry("ALPHA~7C.DAT", 4, 31);
        var second = fixture.Entry("ALPHA~97.DAT", 4, 32);
        string a = fixture.Write("AlphaDetail.dat", [1, 2, 3, 4]), b = fixture.Write("AlphaGeneral.dat", [4, 3, 2, 1]);
        var entries = reverse ? new[] { second, first } : new[] { first, second };
        var matches = new Dictionary<string, SkeletonSourceMatch>
        { [first.Path] = new(first, a, "", false, "Same-directory exact size + DIC-proven local extent/name bracket", "Data/AlphaDetail.dat") };
        Assert.Empty(fixture.ParentRescan(entries, matches));
        Assert.False(matches.ContainsKey(second.Path));
        var revisited = new SkeletonSourceMatch(first, a, "", false, "DICSimulator PROVEN_PARENT_RESCAN_SIZE_TIMESTAMP", "Data/AlphaDetail.dat");
        Assert.True(DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(revisited));
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void ParentTimestampSingletonMustAlsoHaveOneReverseTargetBeforeClaims()
    {
        using var fixture = new Fixture();
        fixture.Write("AlphaDetail.dat", [1, 2, 3, 4]);
        var entries = new[] { fixture.Entry("ALPHA~7C.DAT", 4, 31), fixture.Entry("ALPHA~97.DAT", 4, 32) };
        var matches = new Dictionary<string, SkeletonSourceMatch>();
        Assert.Empty(fixture.ParentRescan(entries, matches));
        Assert.Empty(matches);
        Assert.Single(fixture.ParentRescan([entries[0]], matches));
    }

    [Fact]
    public void StrictParentFamiliesCanStillResolveIndependentReciprocalSingletons()
    {
        using var fixture = new Fixture();
        fixture.Write("AlphaLong.dat", [1, 2, 3, 4]); fixture.Write("BetaLong.dat", [4, 3, 2, 1]);
        var entries = new[] { fixture.Entry("ALPHA~1.DAT", 4, 31), fixture.Entry("BETA~1.DAT", 4, 32) };
        var matches = new Dictionary<string, SkeletonSourceMatch>();
        Assert.Equal(2, fixture.ParentRescan(entries, matches).Count);
        Assert.All(matches.Values, match => Assert.Equal("DICSimulator PROVEN_PARENT_STRICT_ALIAS_SIZE_TIMESTAMP", match.MatchMethod));
    }

    [Theory]
    [InlineData("DICSimulator PROVEN_PARENT_RESCAN_SIZE_TIMESTAMP", false)]
    [InlineData("Same-directory exact size + DIC-proven local extent/name bracket", false)]
    [InlineData("Same-directory exact size + DIC-proven numeric alias name rank", false)]
    [InlineData("ISO9660 exact relative path+filename+size", true)]
    [InlineData("DIC whole-image hash-verified ambiguous source", true)]
    public void WeakChoicesCannotBecomeIndependentExtentAnchors(string method, bool expected)
    {
        var entry = new SkeletonContentEntry("/DATA/ALPHA.DAT", 30, 4, null, null);
        Assert.Equal(expected, SkeletonResurrectionService.IsIndependentDicBracketAnchor(new(entry, "unused", "", false, method, "Data/Alpha.dat")));
    }

    [Fact]
    public async Task PhysicalNeighborsDoNotChooseBetweenIntrinsicallyAmbiguousNames()
    {
        using var fixture = new Fixture();
        fixture.Write("AlphaA.bin", [1]); fixture.Write("AlphaM.bin", [1, 2]);
        fixture.Write("AlphaDetail.dat", [1, 2, 3, 4]); fixture.Write("AlphaZulu.dat", [4, 3, 2, 1]);
        var entries = new[] { fixture.Entry("ALPHAA.BIN", 1, 30), fixture.Entry("ALPHA~7C.DAT", 4, 31),
            fixture.Entry("ALPHAM.BIN", 2, 32), fixture.Entry("ALPHA~97.DAT", 4, 35) }
            .Select(entry => entry with { RecordingTime = null }).ToArray();
        var matches = await new SkeletonResurrectionService().MatchSourcesAsync(fixture.Inspection(entries), fixture.Source, true, false, false);
        Assert.True(matches.ContainsKey(entries[0].Path)); Assert.True(matches.ContainsKey(entries[2].Path));
        Assert.False(matches.ContainsKey(entries[1].Path)); Assert.False(matches.ContainsKey(entries[3].Path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    public async Task MultiHexAssignmentsAreCandidatesUntilEveryTargetHashVerifies(string? wrongHash)
    {
        using var fixture = new Fixture();
        string anchor = fixture.Write("ANCHOR.TXT", [42]);
        string a = fixture.Write("AlphaDetail.dat", [1, 2, 3, 4]), b = fixture.Write("AlphaGeneral.dat", [4, 3, 2, 1]);
        var entries = new[] { fixture.Entry("ANCHOR.TXT", 1, 30), fixture.Entry("ALPHA~7C.DAT", 4, 31), fixture.Entry("ALPHA~97.DAT", 4, 32) };
        var expected = File.ReadAllBytes(fixture.Image);
        expected[30 * 2048] = 42;
        new byte[] { 4, 3, 2, 1 }.CopyTo(expected, 31 * 2048); new byte[] { 1, 2, 3, 4 }.CopyTo(expected, 32 * 2048);
        string target = Path.Combine(fixture.Root, "target.iso"); File.WriteAllBytes(target, expected);
        var hashes = await new HashCalculationService().CalculateAsync(target, new());
        var inspection = fixture.Inspection(entries) with
        {
            ExpectedImageCrc32 = hashes.Hashes["CRC32"],
            ExpectedImageMd5 = wrongHash == "MD5" ? new string('0', 32) : hashes.Hashes["MD5"],
            ExpectedImageSha1 = wrongHash == "SHA-1" ? new string('0', 40) : hashes.Hashes["SHA-1"]
        };
        var original = File.ReadAllBytes(fixture.Image);
        var matches = new Dictionary<string, SkeletonSourceMatch>
        { [entries[0].Path] = new(entries[0], anchor, "", false, "ISO9660 exact relative path+filename+size", "Data/ANCHOR.TXT") };
        var recovered = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection, matches, fixture.Source);
        Assert.Equal(wrongHash is null, recovered is not null);
        Assert.Single(matches); Assert.Equal(original, File.ReadAllBytes(fixture.Image));
        if (recovered is not null)
        {
            Assert.Equal(b, recovered.Matches[entries[1].Path].SourcePath); Assert.Equal(a, recovered.Matches[entries[2].Path].SourcePath);
            Assert.Equal(expected, File.ReadAllBytes(recovered.VerifiedImagePath)); File.Delete(recovered.VerifiedImagePath);
        }
        Assert.Empty(Directory.GetFiles(fixture.Root, ".dic-ambiguity-*"));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"dic-hex-identity-{Guid.NewGuid():N}");
        public string Source { get; }
        public string Image { get; }
        private readonly DateTimeOffset time = new(1997, 2, 3, 4, 5, 6, TimeSpan.Zero);
        public Fixture()
        {
            Source = Path.Combine(Root, "files"); Directory.CreateDirectory(Path.Combine(Source, "Data"));
            Image = Path.Combine(Root, "disc.iso"); var image = new byte[80 * 2048];
            image[16 * 2048] = 1; "CD001"u8.CopyTo(image.AsSpan(16 * 2048 + 1)); image[16 * 2048 + 6] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(16 * 2048 + 80), 80);
            BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(16 * 2048 + 84), 80);
            image[17 * 2048] = 255; "CD001"u8.CopyTo(image.AsSpan(17 * 2048 + 1)); image[17 * 2048 + 6] = 1;
            File.WriteAllBytes(Image, image);
        }
        public string Write(string name, byte[] payload)
        {
            string path = Path.Combine(Source, "Data", name); File.WriteAllBytes(path, payload); File.SetLastWriteTimeUtc(path, time.UtcDateTime); return path;
        }
        public SkeletonContentEntry Entry(string name, int length, uint lba) => new("/DATA/" + name, lba, length, null, null,
            RequiresSource: true, RecordingTime: time);
        public SkeletonInspectionResult Inspection(SkeletonContentEntry[] entries) => new(Image, "", SkeletonImageKind.Cooked2048,
            2048, 0, 80, entries, "", entries.Length, 0, SkeletonSourceKind.DiscImageCreator);
        public IReadOnlyList<SkeletonSourceMatch> ParentRescan(SkeletonContentEntry[] entries, Dictionary<string, SkeletonSourceMatch> matches)
        {
            var files = Directory.GetFiles(Source, "*", SearchOption.AllDirectories).Select(path => new FileInfo(path)).ToArray();
            return SkeletonResurrectionService.MatchProvenParentTimestampFiles(Inspection(entries), matches, files,
                files.ToDictionary(file => file.FullName, file => "Data/" + file.Name), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DATA"] = "Data" }, default);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
