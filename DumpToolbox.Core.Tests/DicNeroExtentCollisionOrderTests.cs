using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicNeroExtentCollisionOrderTests
{
    [Fact]
    public void TargetDataOrderOverridesBothNameSortsAndConsumesDecimalWidth()
    {
        var targets = Enumerable.Range(1, 12).Select(rank => new SkeletonResurrectionService.NeroCollisionTarget(
            rank == 1 ? "COUNTER_.DAT" : "COUNTER_"[..(8 - rank.ToString().Length)] + rank + ".DAT",
            100 + rank * 7)).Reverse().ToArray();
        Assert.True(SkeletonResurrectionService.TryOrderNeroCollisionTargets("COUNTER_.DAT", false, targets, out var ordered));
        Assert.Equal("COUNTE10.DAT", ordered[9].Alias);
        Assert.Equal(107, ordered[0].FirstFileLba);
    }

    [Theory]
    [InlineData(null, 20L)]
    [InlineData(20L, 20L)]
    [InlineData(0L, 20L)]
    [InlineData(30L, 20L)]
    public void UnknownTiedOrContradictoryExtentsDoNotSelectAnOrder(long? first, long second)
    {
        Assert.False(SkeletonResurrectionService.TryOrderNeroCollisionTargets("COUNTER_.DAT", false,
            [new("COUNTER_.DAT", first), new("COUNTER2.DAT", second)], out _));
    }

    [Fact]
    public void DirectoryRankUsesMinimumDescendantFileNotItsOwnDirectoryExtent()
    {
        SkeletonContentEntry[] entries =
        [
            new("/CARNIVO2", 199, 2048, null, null, IsoFileFlags: 2),
            new("/CARNIVOR", 200, 2048, null, null, IsoFileFlags: 2),
            new("/CARNIVO2/nested/later.bin", 900, 5, null, null, IsoRecordExtentLba: 44797),
            new("/CARNIVOR/nested/first.bin", 901, 5, null, null, IsoRecordExtentLba: 44540),
            new("/CARNIVOR2/unrelated.bin", 10, 5, null, null)
        ];
        Assert.True(SkeletonResurrectionService.TryOrderNeroCollisionTargets("CARNIVOR", true,
            [new("CARNIVO2", SkeletonResurrectionService.FirstNeroTargetFileLba(entries, "/CARNIVO2")),
             new("CARNIVOR", SkeletonResurrectionService.FirstNeroTargetFileLba(entries, "/CARNIVOR"))], out _));
        Assert.Null(SkeletonResurrectionService.FirstNeroTargetFileLba(entries, "/empty"));
        Assert.Null(SkeletonResurrectionService.FirstNeroTargetFileLba(
            entries.Append(new("/CARNIVOR/unknown.bin", 30, 5, null, null, CanRestore: false)), "/CARNIVOR"));
    }

    [Theory]
    [InlineData("NERO BURNING ROM")]
    [InlineData("NERO - BURNING ROM")]
    [InlineData("NERO___BURNING_ROM")]
    public void PreferredPlanUsesTargetExtentAndIndependentSizesWithoutTouchingInputs(string application)
    {
        using var f = new Fixture(application);
        var original = File.ReadAllBytes(f.Inspection.SkeletonPath);
        var plans = SkeletonResurrectionService.BuildNeroAliasPlans(f.Inspection, f.Matches, f.Root, default);
        Assert.NotEmpty(plans);
        Assert.Equal(f.LastNameSource, plans[0][f.First.Path].SourcePath);
        Assert.Equal(SkeletonResurrectionService.NeroTargetExtentAliasCandidate, plans[0][f.First.Path].MatchMethod);
        Assert.False(DicLogImportService.MatchMethodProvesJolietIdentity(plans[0][f.First.Path].MatchMethod));
        Assert.Single(f.Matches);
        Assert.Equal(original, File.ReadAllBytes(f.Inspection.SkeletonPath));
        Assert.DoesNotContain(plans.Skip(1), p => p.All(pair => plans[0].TryGetValue(pair.Key, out var other) && other.SourcePath == pair.Value.SourcePath));
    }

    [Fact]
    public void EqualSizedPayloadsRetainLexicalFallbacksInsteadOfInventingTargetIdentities()
    {
        using var f = new Fixture(equalSizes: true);
        var plans = SkeletonResurrectionService.BuildNeroAliasPlans(f.Inspection, f.Matches, f.Root, default);
        Assert.NotEmpty(plans);
        Assert.DoesNotContain(plans, p => p.Values.Any(m => m.MatchMethod == SkeletonResurrectionService.NeroTargetExtentAliasCandidate));
        Assert.Contains(plans, p => p.Values.Any(m => m.MatchMethod == "Nero primary-name allocator candidate"));
    }

    [Fact]
    public void TiedExtentsRetainExistingAllocatorFallbacks()
    {
        using var f = new Fixture(equalSizes: true);
        var inspection = f.Inspection with { Entries = f.Inspection.Entries.Select(e => e == f.Second ? e with { IsoRecordExtentLba = f.First.IsoRecordExtentLba } : e).ToArray() };
        var plans = SkeletonResurrectionService.BuildNeroAliasPlans(inspection, f.Matches, f.Root, default);
        Assert.NotEmpty(plans);
        Assert.DoesNotContain(plans, p => p.Values.Any(m => m.MatchMethod == SkeletonResurrectionService.NeroTargetExtentAliasCandidate));
    }

    [Fact]
    public void NonNeroAndNonDicInputsDoNotEnableTheRule()
    {
        using var f = new Fixture("OTHER FORMATTER");
        Assert.Empty(SkeletonResurrectionService.BuildNeroAliasPlans(f.Inspection, f.Matches, f.Root, default));
        using var nero = new Fixture();
        Assert.Empty(SkeletonResurrectionService.BuildNeroAliasPlans(nero.Inspection with { SourceKind = SkeletonSourceKind.Redumper }, nero.Matches, nero.Root, default));
    }

    [Fact]
    public void EmptySourceMemberDoesNotSilentlyDisappearFromTheAllocationSequence()
    {
        using var f = new Fixture();
        File.WriteAllBytes(Path.Combine(f.Root, "Data", "counter_empty.dat"), []);
        var plans = SkeletonResurrectionService.BuildNeroAliasPlans(f.Inspection, f.Matches, f.Root, default);
        Assert.DoesNotContain(plans, p => p.Values.Any(m => m.MatchMethod == SkeletonResurrectionService.NeroTargetExtentAliasCandidate));
    }

    [Fact]
    public void AnIndependentEqualSizeIdentityCanResolveTheRemainingMember()
    {
        using var f = new Fixture(equalSizes: true);
        f.Matches[f.First.Path] = new(f.First, f.LastNameSource, "", false, "exact", "Data/counter_z.dat", SourceImageLba: 9999);
        var plans = SkeletonResurrectionService.BuildNeroAliasPlans(f.Inspection, f.Matches, f.Root, default);
        Assert.NotEmpty(plans);
        Assert.Equal(Path.Combine(f.Root, "Data", "counter_a.dat"), plans[0][f.Second.Path].SourcePath);
        Assert.Equal("exact", plans[0][f.First.Path].MatchMethod);
        Assert.Equal(SkeletonResurrectionService.NeroTargetExtentAliasCandidate, plans[0][f.Second.Path].MatchMethod);
    }

    [Fact]
    public void LexicalRankGuessesDoNotBecomeIndependentAnchors()
    {
        using var f = new Fixture(equalSizes: true);
        f.Matches[f.First.Path] = new(f.First, f.LastNameSource, "", false,
            "Joliet Level-1 collision directory: source lexical rank -> DIC extent rank + exact per-pair size", "Data/counter_z.dat");
        var plans = SkeletonResurrectionService.BuildNeroAliasPlans(f.Inspection, f.Matches, f.Root, default);
        Assert.DoesNotContain(plans, p => p.Values.Any(m => m.MatchMethod == SkeletonResurrectionService.NeroTargetExtentAliasCandidate));
    }

    [Fact]
    public void DirectoryCollisionsAreCheckedAgainstTargetSubtreeDataOrder()
    {
        using var f = new Fixture();
        string firstDir = Path.Combine(f.Root, "carnivores2"), secondDir = Path.Combine(f.Root, "carnivores");
        Directory.CreateDirectory(firstDir); Directory.CreateDirectory(secondDir);
        string a = Path.Combine(firstDir, "first.bin"), b = Path.Combine(secondDir, "later.bin");
        File.WriteAllBytes(a, [1]); File.WriteAllBytes(b, [2]);
        var first = new SkeletonContentEntry("/CARNIVOR/FIRST.BIN", 160, 1, null, null, RequiresSource: true);
        var second = new SkeletonContentEntry("/CARNIVO2/LATER.BIN", 180, 1, null, null, RequiresSource: true);
        var inspection = f.Inspection with { Entries = f.Inspection.Entries.Concat([first, second]).ToArray() };
        f.Matches[first.Path] = new(first, a, "", false, "exact", "carnivores2/first.bin");
        f.Matches[second.Path] = new(second, b, "", false, "exact", "carnivores/later.bin");
        Assert.Equal(SkeletonResurrectionService.NeroTargetExtentAliasCandidate,
            SkeletonResurrectionService.BuildNeroAliasPlans(inspection, f.Matches, f.Root, default)[0][f.First.Path].MatchMethod);

        // Same paths and payloads, contradictory TARGET extent order: defer to
        // fallbacks, rather than guessing from source names or directory order.
        var swapped = inspection with { Entries = inspection.Entries.Select(e => e == first ? e with { IsoRecordExtentLba = 190 } : e).ToArray() };
        Assert.DoesNotContain(SkeletonResurrectionService.BuildNeroAliasPlans(swapped, f.Matches, f.Root, default),
            p => p.Values.Any(m => m.MatchMethod == SkeletonResurrectionService.NeroTargetExtentAliasCandidate));
    }

    [Fact]
    public void UnknownEmptyDirectorySiblingRetainsFallbacks()
    {
        using var f = new Fixture();
        // Keep the old lexical model independently viable in this fixture.
        File.WriteAllBytes(f.LastNameSource, new byte[17]);
        File.WriteAllBytes(Path.Combine(f.Root, "Data", "counter_a.dat"), new byte[13]);
        Directory.CreateDirectory(Path.Combine(f.Root, "carnivores"));
        Directory.CreateDirectory(Path.Combine(f.Root, "carnivores2"));
        var plans = SkeletonResurrectionService.BuildNeroAliasPlans(f.Inspection, f.Matches, f.Root, default);
        Assert.NotEmpty(plans);
        Assert.DoesNotContain(plans, p => p.Values.Any(m => m.MatchMethod == SkeletonResurrectionService.NeroTargetExtentAliasCandidate));
    }

    [Fact]
    public void HostCreationOrderCannotSelectTheAllocationOrder()
    {
        using var f = new Fixture();
        File.Delete(f.LastNameSource); File.WriteAllBytes(f.LastNameSource, new byte[13]);
        Assert.Equal(f.LastNameSource,
            SkeletonResurrectionService.BuildNeroAliasPlans(f.Inspection, f.Matches, f.Root, default)[0][f.First.Path].SourcePath);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "NeroExtentOrder-" + Guid.NewGuid().ToString("N"));
        public SkeletonContentEntry First { get; }
        public SkeletonContentEntry Second { get; }
        public string LastNameSource { get; }
        public SkeletonInspectionResult Inspection { get; }
        public Dictionary<string, SkeletonSourceMatch> Matches { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Fixture(string application = "NERO BURNING ROM", bool equalSizes = false)
        {
            Directory.CreateDirectory(Path.Combine(Root, "Data"));
            LastNameSource = Path.Combine(Root, "Data", "counter_z.dat");
            File.WriteAllBytes(LastNameSource, new byte[equalSizes ? 17 : 13]);
            File.WriteAllBytes(Path.Combine(Root, "Data", "counter_a.dat"), new byte[17]);
            string anchor = Path.Combine(Root, "Data", "anchor.bin"); File.WriteAllBytes(anchor, [1]);
            // Wrapper extent order is deliberately different: ISO record extents
            // are authoritative. No donor LBA or host sort supplies the ranking.
            First = new("/DATA/COUNTER_.DAT", 300, equalSizes ? 17 : 13, null, null, RequiresSource: true, IsoRecordExtentLba: 80);
            Second = new("/DATA/COUNTER2.DAT", 200, 17, null, null, RequiresSource: true, IsoRecordExtentLba: 100);
            var marker = new SkeletonContentEntry("/DATA/ANCHOR.BIN", 70, 1, null, null, RequiresSource: true);
            Matches[marker.Path] = new(marker, anchor, "", false, "exact", "Data/anchor.bin", SourceImageLba: 9999);
            byte[] image = new byte[400 * 2048]; image[16 * 2048] = 1;
            Encoding.ASCII.GetBytes("CD001").CopyTo(image, 16 * 2048 + 1);
            Encoding.ASCII.GetBytes(application).CopyTo(image, 16 * 2048 + 574);
            string skeleton = Path.Combine(Root, "skeleton.bin"); File.WriteAllBytes(skeleton, image);
            Inspection = new(skeleton, "", SkeletonImageKind.Cooked2048, 2048, 0, 400, [marker, First, Second], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
