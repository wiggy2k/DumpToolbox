using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicZeroBodyRecoveryTests
{
    [Fact]
    public async Task LongLoggedZeroRunCombinesWithIndependentMetadataAndVerifiesEveryHash()
    {
        using var fixture = new Fixture(6003);
        var errors = Enumerable.Range(1, 6001).Select(n => (long)n).ToHashSet();
        byte[] expected = (byte[])fixture.Baseline.Clone();
        foreach (long lba in errors) expected.AsSpan((int)lba * 2352 + 16, 2336).Clear();
        byte[] first = expected.AsSpan(0, 2352).ToArray();
        first[100] = 37; SkeletonResurrectionService.RebuildForm1ProtectionFields(first);
        first.CopyTo(expected, 0);
        var inspection = fixture.Inspection(errors, expected);
        var service = new DicRawErrorRecoveryService();

        Assert.Null(await service.TryRecoverAsync(inspection, fixture.Path));
        Assert.Equal(fixture.Baseline, File.ReadAllBytes(fixture.Path));
        var zero = DicRawErrorRecoveryService.PreviewLoggedZeroBodyPatches(inspection, fixture.Path);
        Assert.Equal(6001, zero.Count);
        Assert.Equal(fixture.Baseline, File.ReadAllBytes(fixture.Path));
        var result = await service.TryRecoverAsync(inspection, fixture.Path, metadataCandidates:
            [new[] { new ImageBytePatch(0, fixture.Baseline.AsSpan(0, 2352).ToArray(), first) }]);
        Assert.NotNull(result);
        Assert.Equal(expected, File.ReadAllBytes(fixture.Path));
    }

    [Theory]
    [InlineData("CRC32")]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    [InlineData("size")]
    public async Task AnySuppliedTargetMismatchPreservesTheBaseline(string mismatch)
    {
        using var fixture = new Fixture(2);
        byte[] expected = (byte[])fixture.Baseline.Clone(); expected.AsSpan(16, 2336).Clear();
        var inspection = fixture.Inspection([0], expected);
        inspection = mismatch switch
        {
            "CRC32" => inspection with { ExpectedImageCrc32 = "00000000" },
            "MD5" => inspection with { ExpectedImageMd5 = new string('0', 32) },
            "SHA-1" => inspection with { ExpectedImageSha1 = new string('0', 40) },
            _ => inspection with { SectorCount = 3 }
        };
        Assert.Null(await new DicRawErrorRecoveryService().TryRecoverAsync(inspection, fixture.Path));
        Assert.Equal(fixture.Baseline, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void PreviewRequiresLoggedZeroPayloadAndPreservesStrongerEvidence()
    {
        using var fixture = new Fixture(9);
        var changed = (byte[])fixture.Baseline.Clone();
        changed[6 * 2352 + 100] = 1; // live data cannot be replaced
        changed[7 * 2352 + 2300] ^= 1; // existing noncanonical parity is stronger evidence
        File.WriteAllBytes(fixture.Path, changed);
        var inspection = fixture.Inspection(Enumerable.Range(0, 8).Select(n => (long)n).ToHashSet(), changed) with
        {
            DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [0] = new byte[2352] },
            DicExactMainInfoLbas = new HashSet<long> { 1 },
            DicExactZeroSectorLbas = new HashSet<long> { 2 },
            DicFill55ExceptHeaderLbas = new HashSet<long> { 3 },
            DicMode1ReservedOverrides = new Dictionary<long, byte[]> { [4] = new byte[8] }
        };
        var patch = Assert.Single(DicRawErrorRecoveryService.PreviewLoggedZeroBodyPatches(inspection, fixture.Path));
        Assert.Equal(5 * 2352, patch.Offset);
        Assert.Equal(changed.AsSpan(5 * 2352, 16).ToArray(), patch.Replacement.AsSpan(0, 16).ToArray());
        Assert.All(patch.Replacement.Skip(16), value => Assert.Equal(0, value));
        Assert.Equal(changed, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void CompleteErrorLogCapturesOutrankTheZeroBodyHypothesis()
    {
        using var fixture = new Fixture(2);
        string log = fixture.Path + "_mainError.txt";
        try
        {
            var text = new System.Text.StringBuilder("========== LBA[0, test] Main Channel ==========\n");
            for (int position = 0; position < 2352; position += 16)
                text.AppendLine($"{position:X4}: {string.Join(' ', fixture.Baseline.Skip(position).Take(Math.Min(16, 2352 - position)).Select(b => b.ToString("X2")))}");
            File.WriteAllText(log, text.ToString());
            var inspection = fixture.Inspection([0, 1], fixture.Baseline) with { CompanionPaths = [log] };
            var patch = Assert.Single(DicRawErrorRecoveryService.PreviewLoggedZeroBodyPatches(inspection, fixture.Path));
            Assert.Equal(2352, patch.Offset);
        }
        finally { File.Delete(log); }
    }

    private sealed class Fixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.GetTempFileName();
        public byte[] Baseline { get; }
        public Fixture(int count)
        {
            Baseline = new byte[count * 2352];
            for (int lba = 0; lba < count; lba++)
                SkeletonResurrectionService.BuildMode1Sector(lba, new byte[2048], Baseline.AsSpan(lba * 2352, 2352));
            File.WriteAllBytes(Path, Baseline);
        }
        public SkeletonInspectionResult Inspection(HashSet<long> errors, byte[] expected) => new(Path, "", SkeletonImageKind.Raw2352,
            2352, 0, Baseline.Length / 2352, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
        {
            DicUnresolvedEccEdcMismatchLbas = errors,
            ExpectedImageCrc32 = Crc32.Compute(expected).ToString("x8"),
            ExpectedImageMd5 = Convert.ToHexString(MD5.HashData(expected)),
            ExpectedImageSha1 = Convert.ToHexString(SHA1.HashData(expected))
        };
        public void Dispose() => File.Delete(Path);
    }
}
