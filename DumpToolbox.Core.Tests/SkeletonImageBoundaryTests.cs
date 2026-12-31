using System.Buffers.Binary;
using System.Security.Cryptography;
using DumpToolbox.Core;

namespace DumpToolbox.Core.Tests;

public sealed class SkeletonImageBoundaryTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task RebuildsOnlyTheHashVerifiedInImagePrefix(int targetMode, int donorMode)
    {
        using var f = await Fixture.Create(targetMode, donorMode);
        var service = new SkeletonResurrectionService();
        var i = await service.InspectAsync(f.Skeleton, f.Manifest);
        var prefix = Assert.Single(i.Entries, e => e.Path == "/CROSS.BIN");
        Assert.Equal(4096, prefix.DataLength);
        Assert.Equal(20497, prefix.IsoDeclaredDataLength);
        Assert.False(Assert.Single(i.Entries, e => e.Path == "/OUTSIDE.BIN").CanRestore);
        var matches = await service.MatchSourceImageAsync(i, f.Donor, false);
        Assert.Equal("ISO/BIN image stored file-prefix SHA1", matches[prefix.Path].MatchMethod);
        Assert.Equal(4096, matches[prefix.Path].SourceLength);
        Assert.Equal(0, SkeletonResurrectionService.CountMissingRequired(i, matches));
        await service.ResurrectAsync(i, matches, f.Output, false);
        Assert.Equal(f.Expected, await File.ReadAllBytesAsync(f.Output));
    }

    [Fact]
    public async Task CompleteDonorPrefixRequiresItsOwnMatchingHash()
    {
        using var f = await Fixture.Create(1, 0, completeDonor: true);
        var service = new SkeletonResurrectionService();
        var i = await service.InspectAsync(f.Skeleton, f.Manifest);
        var matches = await service.MatchSourceImageAsync(i, f.Donor, false);
        Assert.Equal("ISO/BIN image target-bounded file-prefix SHA1", matches["/CROSS.BIN"].MatchMethod);
        await service.ResurrectAsync(i, matches, f.Output, false);
        Assert.Equal(f.Expected, await File.ReadAllBytesAsync(f.Output));
    }

    [Fact]
    public async Task ExtractedStoredPrefixCanAlsoBeMatched()
    {
        using var f = await Fixture.Create(1, 0);
        string folder = Path.Combine(f.Root, "files"); Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "ONE.BIN"), f.Cooked.AsMemory(21 * 2048, 2048).ToArray());
        await File.WriteAllBytesAsync(Path.Combine(folder, "CROSS.BIN"), f.Cooked.AsMemory(22 * 2048, 4096).ToArray());
        var service = new SkeletonResurrectionService();
        var i = await service.InspectAsync(f.Skeleton, f.Manifest);
        var matches = await service.MatchSourcesAsync(i, folder, false, true);
        await service.ResurrectAsync(i, matches, f.Output, false);
        Assert.Equal(f.Expected, await File.ReadAllBytesAsync(f.Output));
    }

    [Theory]
    [InlineData("CRC32")]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    public async Task WrongWholeImageHashRejectsCandidateAndPreservesExistingOutput(string wrong)
    {
        using var f = await Fixture.Create(1, 0, wrongTarget: wrong);
        byte[] existing = [8, 6, 7, 5, 3, 0, 9];
        await File.WriteAllBytesAsync(f.Output, existing);
        var service = new SkeletonResurrectionService();
        var i = await service.InspectAsync(f.Skeleton, f.Manifest);
        var matches = await service.MatchSourceImageAsync(i, f.Donor, false);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ResurrectAsync(i, matches, f.Output, false));
        Assert.Equal(existing, await File.ReadAllBytesAsync(f.Output));
        Assert.False(File.Exists(f.Output + ".partial"));
    }

    [Fact]
    public async Task NoWholeImageTargetCannotAcceptBoundaryLimitedRebuild()
    {
        using var f = await Fixture.Create(1, 0);
        File.Delete(Path.Combine(f.Root, "disc.log"));
        var service = new SkeletonResurrectionService();
        var i = await service.InspectAsync(f.Skeleton, f.Manifest);
        var matches = await service.MatchSourceImageAsync(i, f.Donor, false);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResurrectAsync(i, matches, f.Output, false));
        Assert.Contains("requires a matching Redumper .log", error.Message);
        Assert.False(File.Exists(f.Output));
    }

    [Fact]
    public async Task WrongPrefixHashDoesNotSupplyTheCrossingFile()
    {
        using var f = await Fixture.Create(1, 0);
        string manifest = await File.ReadAllTextAsync(f.Manifest);
        await File.WriteAllTextAsync(f.Manifest, manifest.Replace(Hash(f.Cooked.AsSpan(22 * 2048, 4096)), new string('1', 40)));
        var service = new SkeletonResurrectionService();
        var i = await service.InspectAsync(f.Skeleton, f.Manifest);
        var matches = await service.MatchSourceImageAsync(i, f.Donor, false);
        Assert.DoesNotContain("/CROSS.BIN", matches.Keys);
        Assert.Equal(1, SkeletonResurrectionService.CountMissingRequired(i, matches));
    }

    private static string Hash(ReadOnlySpan<byte> b) => Convert.ToHexString(SHA1.HashData(b)).ToLowerInvariant();

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "skeleton-boundary-" + Guid.NewGuid().ToString("N"));
        public string Skeleton => Path.Combine(Root, "disc.skeleton");
        public string Manifest => Path.Combine(Root, "disc.hash");
        public string Donor => Path.Combine(Root, "donor.img");
        public string Output => Path.Combine(Root, "rebuilt.bin");
        public byte[] Cooked { get; private set; } = [];
        public byte[] Expected { get; private set; } = [];

        public static async Task<Fixture> Create(int targetMode, int donorMode, bool completeDonor = false, string? wrongTarget = null)
        {
            var f = new Fixture(); Directory.CreateDirectory(f.Root);
            f.Cooked = new byte[24 * 2048];
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "BOUNDARY_TEST"u8.CopyTo(pvd.AsSpan(40)); Both(pvd, 80, 64);
            Record(pvd, 156, 20, 2048, 2, [0]); pvd.CopyTo(f.Cooked, 16 * 2048);
            f.Cooked[17 * 2048] = 255; "CD001"u8.CopyTo(f.Cooked.AsSpan(17 * 2048 + 1)); f.Cooked[17 * 2048 + 6] = 1;
            var dir = new byte[2048]; int at = Record(dir, 0, 20, 2048, 2, [0]);
            at += Record(dir, at, 20, 2048, 2, [1]); at += Record(dir, at, 21, 2048, 0, "ONE.BIN;1"u8.ToArray());
            at += Record(dir, at, 22, 20497, 0, "CROSS.BIN;1"u8.ToArray());
            Record(dir, at, 40, 100, 0, "OUTSIDE.BIN;1"u8.ToArray()); dir.CopyTo(f.Cooked, 20 * 2048);
            new Random(83619).NextBytes(f.Cooked.AsSpan(21 * 2048, 3 * 2048));
            f.Expected = Image(f.Cooked, targetMode); byte[] skeleton = f.Expected.ToArray();
            for (int l = 21; l < 24; l++) if (targetMode == 0) skeleton.AsSpan(l * 2048, 2048).Clear();
                else { skeleton.AsSpan(l * 2352 + (targetMode == 1 ? 16 : 24), 2048).Clear(); skeleton.AsSpan(l * 2352 + (targetMode == 1 ? 2064 : 2072)).Slice(0, targetMode == 1 ? 288 : 280).Clear(); }
            await File.WriteAllBytesAsync(f.Skeleton, skeleton);
            byte[] donor = f.Cooked.ToArray(); if (completeDonor) Array.Resize(ref donor, 48 * 2048);
            // A source volume descriptor must never replace skeleton metadata.
            "DIFFERENT_DONOR"u8.CopyTo(donor.AsSpan(16 * 2048 + 40));
            await File.WriteAllBytesAsync(f.Donor, Image(donor, donorMode));
            await File.WriteAllTextAsync(f.Manifest, $"{SkeletonResurrectionService.ZeroSystemAreaSha1} SYSTEM_AREA\n{Hash(f.Cooked.AsSpan(21 * 2048, 2048))} /ONE.BIN\n{Hash(f.Cooked.AsSpan(22 * 2048, 4096))} /CROSS.BIN\n{SkeletonResurrectionService.EmptySha1} GAP_0000040\n");
            string crc = Crc32.Compute(f.Expected, 0).ToString("x8"), md5 = Convert.ToHexString(MD5.HashData(f.Expected)).ToLowerInvariant(), sha1 = Hash(f.Expected);
            if (wrongTarget == "CRC32") crc = "11111111"; if (wrongTarget == "MD5") md5 = new string('1', 32); if (wrongTarget == "SHA-1") sha1 = new string('1', 40);
            await File.WriteAllTextAsync(Path.Combine(f.Root, "disc.log"), $"<rom name=\"disc.bin\" size=\"{f.Expected.Length}\" crc=\"{crc}\" md5=\"{md5}\" sha1=\"{sha1}\" />\n");
            return f;
        }

        private static byte[] Image(byte[] cooked, int mode)
        {
            if (mode == 0) return cooked.ToArray();
            var raw = new byte[cooked.Length / 2048 * 2352];
            for (int l = 0; l < cooked.Length / 2048; l++)
                Iso2BinService.BuildRawSectorFromCooked(cooked.AsSpan(l * 2048, 2048), raw.AsSpan(l * 2352, 2352), l, mode == 1 ? CdSectorMode.Mode1 : CdSectorMode.Mode2Form1);
            return raw;
        }
        private static void Both(Span<byte> b, int p, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(b[p..], value); BinaryPrimitives.WriteUInt32BigEndian(b[(p + 4)..], value); }
        private static int Record(byte[] b, int p, uint lba, uint length, byte flags, byte[] id)
        {
            int n = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0); b[p] = (byte)n; Both(b, p + 2, lba); Both(b, p + 10, length);
            b[p + 25] = flags; b[p + 28] = 1; b[p + 31] = 1; b[p + 32] = (byte)id.Length; id.CopyTo(b, p + 33); return n;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
