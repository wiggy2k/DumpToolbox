using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicLiteralCollisionIdentityTests
{
    [Theory]
    [InlineData("TILE__", 2, 3, false)]
    [InlineData("FRAME_", 1, 2, false)]
    [InlineData("ASSET_", 3, 4, true)]
    public async Task DistinctLiteralNumericSiblingsKeepTheirOwnPayloads(string prefix, int first, int second, bool reverse)
    {
        using var fixture = new Fixture();
        string[] names = [$"{prefix}_{first}.DAT", $"{prefix}_{second}.DAT"];
        fixture.Write(names[0], [1, 2, 3, 4]);
        fixture.Write(names[1], [4, 3, 2, 1]);
        SkeletonContentEntry[] entries = names.Select((name, index) => fixture.Entry(name, 30u + (uint)index)).ToArray();
        if (reverse) Array.Reverse(entries);

        var matches = await fixture.Match(entries);

        Assert.Equal(2, matches.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal(entry.Path.TrimStart('/'), matches[entry.Path].SourceRelativePath);
            Assert.Equal("ISO9660 exact relative path+filename+size", matches[entry.Path].MatchMethod);
        });
    }

    [Fact]
    public async Task LongNameWithoutAnExactIdentityStillPreventsLiteralPreference()
    {
        using var fixture = new Fixture();
        fixture.Write("ASSET__2.DAT", [1, 2, 3, 4]);
        fixture.Write("ASSET__3.DAT", [4, 3, 2, 1]);
        fixture.Write("ASSET descriptive name.DAT", [5, 6, 7, 8]);
        var entries = new[] { fixture.Entry("ASSET__2.DAT", 30), fixture.Entry("ASSET__3.DAT", 31) };

        var matches = await fixture.Match(entries);

        Assert.Empty(matches);
    }

    [Fact]
    public async Task CollisionFallbackCountsTheOrdinaryCandidateInsteadOfSwappingIt()
    {
        using var fixture = new Fixture();
        // The literal stem is longer than Level-1: it cannot use the reciprocal
        // literal rule, but still competes with the weak numbered collision alias.
        fixture.Write("ASSET descriptive name.DAT", [1, 2, 3, 4]);
        fixture.Write("ASSET__3.DAT", [4, 3, 2, 1]);
        var entries = new[] { fixture.Entry("ASSET__2.DAT", 30), fixture.Entry("ASSET__3.DAT", 31) };

        var matches = await fixture.Match(entries);

        Assert.Empty(matches);
    }

    [Fact]
    public async Task GenuineLongNameCollisionCanStillUseUniqueExactSizes()
    {
        using var fixture = new Fixture(ceQuadrat: false);
        fixture.Write("MAR2009_payload_x64.cab", [1, 2, 3, 4]);
        fixture.Write("MAR2009_payload_x86.cab", [5, 6, 7]);
        SkeletonContentEntry[] entries =
        [fixture.Entry("MAR2009_.CAB", 30), fixture.Entry("MAR20092.CAB", 31) with { DataLength = 3 }];

        var matches = await fixture.Match(entries);

        Assert.Equal(2, matches.Count);
        Assert.EndsWith("MAR2009_payload_x64.cab", matches[entries[0].Path].SourcePath);
        Assert.EndsWith("MAR2009_payload_x86.cab", matches[entries[1].Path].SourcePath);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), $"dic-literal-identity-{Guid.NewGuid():N}");
        private readonly string skeleton;
        private readonly string source;

        public Fixture(bool ceQuadrat = true)
        {
            source = Path.Combine(root, "files");
            Directory.CreateDirectory(Path.Combine(source, "DATA"));
            skeleton = Path.Combine(root, "disc.iso");
            byte[] image = new byte[17 * 2048];
            image[16 * 2048] = 1;
            "CD001"u8.CopyTo(image.AsSpan(16 * 2048 + 1));
            if (ceQuadrat) Encoding.ASCII.GetBytes("CEQUADRAT 32BIT ISO-9660 FORMATTER").CopyTo(image, 16 * 2048 + 446);
            File.WriteAllBytes(skeleton, image);
        }

        public void Write(string name, byte[] payload) => File.WriteAllBytes(Path.Combine(source, "DATA", name), payload);
        public SkeletonContentEntry Entry(string name, uint lba) => new("/DATA/" + name, lba, 4, null, null, RequiresSource: true);
        public Task<IReadOnlyDictionary<string, SkeletonSourceMatch>> Match(SkeletonContentEntry[] entries)
            => new SkeletonResurrectionService().MatchSourcesAsync(new SkeletonInspectionResult(skeleton, "", SkeletonImageKind.Cooked2048,
                2048, 0, 17, entries, "", entries.Length, 0, SkeletonSourceKind.DiscImageCreator), source, true, forceRehash: false, useHistoryDatabase: false);
        public void Dispose() => Directory.Delete(root, true);
    }
}
