using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicPrngSignatureRecoveryTests
{
    [Theory]
    [InlineData(64, 12345u)]
    [InlineData(123, 7654321u)]
    public async Task RecoversIndependentSeedsAndAllocations(int start, uint seed)
    {
        using var f = await Fixture.Create(start, seed);
        var result = await new DicPrngSignatureRecoveryService().TryRecoverAsync(f.Inspection, f.Image);
        Assert.NotNull(result);
        Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.prng-signature"));
    }

    [Theory]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    [InlineData("CRC32")]
    [InlineData("unlogged payload")]
    [InlineData("missing fault")]
    [InlineData("exact capture")]
    [InlineData("exact zero")]
    [InlineData("unknown mode")]
    [InlineData("no strong hash")]
    public async Task RejectsIncompleteContradictoryAndNonmatchingEvidence(string problem)
    {
        using var f = await Fixture.Create(80, 987654u);
        var i = f.Inspection;
        switch (problem)
        {
            case "MD5": i = i with { ExpectedImageMd5 = new string('0', 32) }; break;
            case "SHA-1": i = i with { ExpectedImageSha1 = new string('0', 40) }; break;
            case "CRC32": i = i with { ExpectedImageCrc32 = "00000000" }; break;
            case "no strong hash": i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null }; break;
            case "unlogged payload":
                using (var file = File.OpenWrite(f.Image)) { file.Position = (80 + 90) * 2352 + 90; file.WriteByte(0xA6); } break;
            case "missing fault": i = i with { DicUnresolvedEccEdcMismatchLbas = i.DicUnresolvedEccEdcMismatchLbas!.Skip(1).ToHashSet() }; break;
            case "exact capture": i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [80 + 63] = new byte[2352] } }; break;
            case "exact zero": i = i with { DicExactZeroSectorLbas = new HashSet<long> { 80 + 63 } }; break;
            case "unknown mode":
                var headers = i.DicRawHeaderOverrides!.ToDictionary(p => p.Key, p => p.Value.ToArray());
                headers[80 + 63][3] = 2; i = i with { DicRawHeaderOverrides = headers }; break;
        }
        var before = File.ReadAllBytes(f.Image);
        Assert.Null(await new DicPrngSignatureRecoveryService().TryRecoverAsync(i, f.Image));
        Assert.Equal(before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.prng-signature"));
    }

    [Fact]
    public async Task CancellationLeavesInputUntouched()
    {
        using var f = await Fixture.Create(70, 124800u);
        var before = File.ReadAllBytes(f.Image);
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicPrngSignatureRecoveryService()
            .TryRecoverAsync(f.Inspection, f.Image, cancellationToken: cancel.Token));
        Assert.Equal(before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.prng-signature"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DicCookedDonorRequiresEveryHashBeforePromotion(bool wrongSha1)
    {
        using var f = await Fixture.Create(86, 1234567u);
        var i = wrongSha1 ? f.Inspection with { ExpectedImageSha1 = new string('0', 40) } : f.Inspection;
        byte[] before = File.ReadAllBytes(f.Cooked);
        string cache = Path.Combine(f.Root, "cache");
        var result = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(i, f.Cooked, cache);
        Assert.Equal(!wrongSha1, result is not null);
        Assert.Equal(before, File.ReadAllBytes(f.Cooked));
        if (result is not null) Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result.FilePath));
        else Assert.Empty(Directory.GetFiles(cache));
    }

    [Fact]
    public async Task DicDonorScanUsesTheHashVerifiedSignatureReconstruction()
    {
        using var f = await Fixture.Create(92, 747474u);
        byte[] before = File.ReadAllBytes(f.Cooked);
        var result = await new DicDonorImageService().MatchAsync(f.Inspection, f.Cooked,
            Path.Combine(f.Root, "cache"), applySameDiscMetadata: false);
        Assert.NotEqual(f.Cooked, result.ImagePath);
        Assert.True(result.SameDisc);
        Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result.ImagePath));
        Assert.Equal(before, File.ReadAllBytes(f.Cooked));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawDonorUsesSharedHiddenPayloadRecoveryAndRequiresEveryHash(bool wrongSha1)
    {
        using var f = await Fixture.Create(86, 1234567u);
        var i = wrongSha1 ? f.Inspection with { ExpectedImageSha1 = new string('0', 40) } : f.Inspection;
        var before = File.ReadAllBytes(f.Image);
        string cache = Path.Combine(f.Root, "raw-cache");
        var result = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(i, f.Image, cache);
        Assert.Equal(!wrongSha1, result is not null);
        Assert.Equal(before, File.ReadAllBytes(f.Image));
        if (result is not null) Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(result.FilePath));
        else Assert.Empty(Directory.GetFiles(cache));
    }

    [Fact]
    public async Task VerifiedMetadataIsPreservedOnlyWhileItsActualBytesMatch()
    {
        using var f = await Fixture.Create(96, 222333u);
        var hashes = await new HashCalculationService().CalculateAsync(f.Target, new());
        var wrong = f.Inspection with { ExpectedImageSha1 = new string('0', 40) };
        DicVerifiedDonorMetadata.Remember(wrong, f.Target, hashes, default);
        Assert.False(DicVerifiedDonorMetadata.StillMatches(wrong, default));
        DicVerifiedDonorMetadata.Remember(f.Inspection, f.Target, hashes, default);
        Assert.True(DicVerifiedDonorMetadata.StillMatches(f.Inspection, default));
        var names = await new DicLogImportService().ApplyMatchedJolietNamesAsync(f.Inspection,
            new Dictionary<string, SkeletonSourceMatch>(), f.Root);
        Assert.False(names.Updated);
        Assert.Contains(names.Warnings, message => message.Contains("complete hash-verified raw reconstruction"));
        var forced = await new DicLogImportService().ApplyMatchedJolietNamesAsync(f.Inspection,
            new Dictionary<string, SkeletonSourceMatch>(), f.Root, forceMatchedJolietNames: true);
        Assert.DoesNotContain(forced.Warnings, message => message.Contains("complete hash-verified raw reconstruction"));
        using (var image = File.OpenWrite(f.Image)) { image.Position = 20 * 2352 + 16 + 100; image.WriteByte(0xEE); }
        Assert.False(DicVerifiedDonorMetadata.StillMatches(f.Inspection, default));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "prng-signature-" + Guid.NewGuid().ToString("N"));
        public string Image => Path.Combine(Root, "provided.bin");
        public string Target => Path.Combine(Root, "target.bin");
        public string Cooked => Path.Combine(Root, "provided.iso");
        public SkeletonInspectionResult Inspection = null!;
        public static async Task<Fixture> Create(int start, uint seed)
        {
            var f = new Fixture(); Directory.CreateDirectory(f.Root);
            int sectors = start + 200; var payload = Enumerable.Range(0, sectors).Select(_ => new byte[2048]).ToArray();
            byte[] Record(string name, int extent, int bytes, bool directory = false, byte[]? extra = null)
            {
                byte[] id = name.Length == 0 ? [0] : Encoding.ASCII.GetBytes(name);
                var r = new byte[33 + id.Length + (id.Length % 2 == 0 ? 1 : 0) + (extra?.Length ?? 0)];
                r[0] = (byte)r.Length; PutBoth(r, 2, extent); PutBoth(r, 10, bytes); r[25] = directory ? (byte)2 : (byte)0;
                r[28] = 1; r[31] = 1; r[32] = (byte)id.Length; id.CopyTo(r, 33);
                extra?.CopyTo(r, r.Length - extra.Length); return r;
            }
            var pvd = payload[16]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            pvd[129] = 8; pvd[130] = 8;
            PutBoth(pvd, 80, sectors); Record("", 20, 2048, true).CopyTo(pvd, 156);
            payload[17][0] = 255; "CD001"u8.CopyTo(payload[17].AsSpan(1)); payload[17][6] = 1;
            var children = Record("MFIMP7.DLL", start, 150 * 2048 + 4).Concat(Record("MFINT7.DLL", start + 160, 4 * 2048)).ToArray();
            var parent = Record("PAYLOAD.DAT;1", 40, 2048, extra: children); parent.CopyTo(payload[20], 0);
            uint state = seed;
            for (int n = 0; n < 151; n++) for (int col = 0; col < 2048; col++)
            { state = unchecked(state * 214013 + 2531011); payload[start + n][col] = (byte)(state >> 16); }
            payload[start].AsSpan(0, 20).Fill(7); payload[start + 1].AsSpan().Fill(19); payload[start + 150].AsSpan(4).Clear();
            int[] shifted = Enumerable.Range(start + 28, 4).ToArray(), zeroHeader = Enumerable.Range(start + 63, 4).ToArray(),
                zeroTail = Enumerable.Range(start + 113, 4).ToArray(), edcOnly = Enumerable.Range(start + 133, 4).ToArray();
            foreach (int l in shifted.Concat(zeroHeader).Concat(zeroTail).Concat(edcOnly)) payload[l].AsSpan(0, 4).Clear();
            var raw = new byte[sectors * 2352]; var headers = new Dictionary<long, byte[]>();
            for (int l = 0; l < sectors; l++)
            {
                var b = new byte[2352]; CdRawSectorCodec.InitializeSector(b, l, 1); payload[l].CopyTo(b, 16);
                if (shifted.Contains(l)) CdRawSectorCodec.WriteSectorAddress(l + 1, b);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(b);
                if (zeroHeader.Contains(l)) b.AsSpan(12, 3).Clear();
                if (zeroTail.Contains(l)) b.AsSpan(2064).Clear();
                if (edcOnly.Contains(l)) b.AsSpan(2064, 4).Clear();
                // Real complete EccEdc streams retain canonical records too.
                headers[l] = b.AsSpan(12, 4).ToArray();
                b.CopyTo(raw, l * 2352);
            }
            File.WriteAllBytes(f.Target, raw);
            var cooked = payload.Select(p => p.ToArray()).ToArray();
            cooked[shifted[0]].AsSpan().Clear();
            foreach (int l in shifted) payload[l].CopyTo(cooked[l + 1], 0);
            foreach (int l in zeroTail) cooked[l].AsSpan().Clear();
            File.WriteAllBytes(f.Cooked, cooked.SelectMany(p => p).ToArray());
            for (int l = 0; l < sectors; l++)
            {
                var b = new byte[2352]; CdRawSectorCodec.InitializeSector(b, l, 1); cooked[l].CopyTo(b, 16);
                if (headers.TryGetValue(l, out var h)) h.CopyTo(b, 12);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(b); b.CopyTo(raw, l * 2352);
            }
            File.WriteAllBytes(f.Image, raw);
            var hashes = await new HashCalculationService().CalculateAsync(f.Target, new());
            f.Inspection = new(f.Image, "", SkeletonImageKind.Raw2352, 2352, 0, sectors, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, hashes.Hashes["CRC32"], hashes.Hashes["MD5"], hashes.Hashes["SHA-1"],
                DicRawHeaderOverrides: headers, DicUnresolvedEccEdcMismatchLbas: zeroHeader.Concat(zeroTail).Concat(edcOnly).Select(l => (long)l).ToHashSet());
            return f;
        }
        private static void PutBoth(byte[] bytes, int at, int value)
        { BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value); BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at + 4), value); }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
