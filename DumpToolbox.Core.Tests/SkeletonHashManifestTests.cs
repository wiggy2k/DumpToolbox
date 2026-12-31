using DumpToolbox.Core;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class SkeletonHashManifestTests
{
    [Theory]
    [InlineData(false, 24, false)]
    [InlineData(false, 136331, false)]
    [InlineData(true, 24, false)]
    [InlineData(true, 136331, false)]
    [InlineData(false, 24, true)]
    [InlineData(false, 136331, true)]
    [InlineData(true, 24, true)]
    [InlineData(true, 136331, true)]
    public async Task EmptyGapAtOrBeyondImageEndIsPreservedWithoutAnOutOfBoundsRegion(bool raw, int lba, bool xa)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"skeleton-empty-gap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string skeleton = Path.Combine(directory, "disc.skeleton");
            string hash = Path.Combine(directory, "disc.hash");
            byte[] cooked = BuildIsoWithManifestlessFiles([1, 2, 3, 4]);
            await File.WriteAllBytesAsync(skeleton, raw ? ToRawMode1(cooked) : cooked);
            string gap = $"GAP_{lba:D7}" + (xa ? ".XA" : "");
            string manifest = $"{SkeletonResurrectionService.EmptySha1} {gap}\n";
            await File.WriteAllTextAsync(hash, manifest);

            var inspection = await new SkeletonResurrectionService().InspectAsync(skeleton, hash);

            var entry = Assert.Single(inspection.Entries, e => e.ManifestPath == gap);
            Assert.Equal(SkeletonSpecialKind.UnmappedHashEntry, entry.SpecialKind);
            Assert.False(entry.CanRestore);
            Assert.Equal(0, entry.DataLength);
            Assert.Equal(SkeletonResurrectionService.EmptySha1, entry.Sha1);
            Assert.Equal(1, inspection.UnmappedHashEntryCount);
            Assert.DoesNotContain(inspection.Entries, e => e.SpecialKind == SkeletonSpecialKind.Gap);
            Assert.Contains(inspection.InspectionWarnings, w => w.Contains(gap, StringComparison.Ordinal));
            Assert.Equal(manifest, await File.ReadAllTextAsync(hash));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false, 24)]
    [InlineData(false, 136331)]
    [InlineData(true, 24)]
    [InlineData(true, 136331)]
    public async Task NonemptyGapOutsideImageStillRejectsInvalidBounds(bool raw, int lba)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"skeleton-nonempty-gap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string skeleton = Path.Combine(directory, "disc.skeleton");
            string hash = Path.Combine(directory, "disc.hash");
            byte[] cooked = BuildIsoWithManifestlessFiles([1, 2, 3, 4]);
            await File.WriteAllBytesAsync(skeleton, raw ? ToRawMode1(cooked) : cooked);
            await File.WriteAllTextAsync(hash, $"{new string('1', 40)} GAP_{lba:D7}\n");

            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new SkeletonResurrectionService().InspectAsync(skeleton, hash));
            Assert.Contains("outside skeleton range", error.Message);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ShortImageWarningsPreserveDeclaredFileAndVolumeMetadata()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"skeleton-short-volume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            byte[] image = BuildIsoWithManifestlessFiles([1, 2, 3, 4]);
            WriteBothEndian32(image.AsSpan(16 * 2048), 80, 40);
            int record = image.AsSpan(20 * 2048, 2048).IndexOf("PRESENT.BIN;1"u8) - 33;
            WriteBothEndian32(image.AsSpan(20 * 2048 + record), 10, 32 * 2048);
            string skeleton = Path.Combine(directory, "disc.skeleton");
            string hash = Path.Combine(directory, "disc.hash");
            await File.WriteAllBytesAsync(skeleton, image);
            await File.WriteAllTextAsync(hash, $"{new string('1', 40)} PRESENT.BIN\n");

            var inspection = await new SkeletonResurrectionService().InspectAsync(skeleton, hash);

            var bounded = Assert.Single(inspection.Entries, e => e.Path == "/PRESENT.BIN");
            Assert.Equal(3 * 2048, bounded.DataLength);
            Assert.Equal(32 * 2048, bounded.IsoDeclaredDataLength);
            Assert.Equal(image, await File.ReadAllBytesAsync(skeleton));
            Assert.Contains(inspection.InspectionWarnings, w => w.Contains("declares 40 sectors", StringComparison.Ordinal));
            Assert.Contains(inspection.InspectionWarnings, w => w.Contains("1 file record(s)", StringComparison.Ordinal));
            string report = SkeletoolFixReportService.Build(inspection, new Dictionary<string, SkeletonSourceMatch>());
            Assert.Contains("[WARNINGS]", report);
            Assert.Contains("declares 40 sectors", report);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InRangeNonemptyGapRemainsRestorable(bool raw)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"skeleton-in-range-gap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            byte[] cooked = BuildIsoWithManifestlessFiles([1, 2, 3, 4]);
            string skeleton = Path.Combine(directory, "disc.skeleton");
            string hash = Path.Combine(directory, "disc.hash");
            await File.WriteAllBytesAsync(skeleton, raw ? ToRawMode1(cooked) : cooked);
            await File.WriteAllTextAsync(hash, $"{new string('1', 40)} GAP_0000023\n");

            var inspection = await new SkeletonResurrectionService().InspectAsync(skeleton, hash);

            var gap = Assert.Single(inspection.Entries, e => e.SpecialKind == SkeletonSpecialKind.Gap);
            Assert.Equal(23u, gap.ExtentLba);
            Assert.Equal(2048, gap.DataLength);
            Assert.True(gap.CanRestore);
            Assert.Empty(inspection.InspectionWarnings);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static byte[] ToRawMode1(byte[] cooked)
    {
        byte[] raw = new byte[cooked.Length / 2048 * 2352];
        for (int lba = 0; lba < cooked.Length / 2048; lba++)
            SkeletonResurrectionService.BuildMode1Sector(lba, cooked.AsSpan(lba * 2048, 2048), raw.AsSpan(lba * 2352, 2352));
        return raw;
    }

    [Fact]
    public async Task InspectionMapsRedumperRootPrefixAndPreservesManifestPath()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"skeletool-root-hash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string skeleton = Path.Combine(directory, "disc.skeleton");
            string hash = Path.Combine(directory, "disc.hash");
            await File.WriteAllBytesAsync(skeleton, BuildIsoWithManifestlessFiles([1, 2, 3, 4]));
            const string sha1 = "0123456789abcdef0123456789abcdef01234567";
            await File.WriteAllTextAsync(hash, $"{sha1} /0/PRESENT.BIN\n{sha1} /0/MISSING.BIN.XA\n");
            var inspection = await new SkeletonResurrectionService().InspectAsync(skeleton, hash);
            var present = Assert.Single(inspection.Entries, entry => entry.Path == "/PRESENT.BIN");
            Assert.Equal(sha1, present.Sha1);
            Assert.Equal("/0/PRESENT.BIN", present.ManifestPath);
            var missing = Assert.Single(inspection.Entries, entry => entry.Path == "/MISSING.BIN");
            Assert.Equal(sha1, missing.XaSha1);
            Assert.Equal("/0/MISSING.BIN.XA", missing.XaManifestPath);
            Assert.DoesNotContain(inspection.Entries, entry => entry.SpecialKind == SkeletonSpecialKind.UnmappedHashEntry);
            Assert.Equal(["/MISSING.BIN"], inspection.FilesMissingFromHashManifest);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RootPrefixDoesNotOverrideRealZeroDirectoryOrInventMissingTargets()
    {
        Assert.Equal(["/FILE.BIN"], SkeletonResurrectionService.FindFilesMissingFromHashManifest(
            ["/FILE.BIN", "/0/FILE.BIN"], ["/0/FILE.BIN"]));
        Assert.Empty(SkeletonResurrectionService.FindFilesMissingFromHashManifest(
            ["/FILE.BIN"], ["/0/FILE.BIN"]));
        Assert.Equal(["/OTHER.BIN"], SkeletonResurrectionService.FindFilesMissingFromHashManifest(
            ["/OTHER.BIN"], ["/0/FILE.BIN"]));
    }
    [Fact]
    public async Task InspectionInfersCanonicalSha1ForManifestlessZeroLengthFiles()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"skeletool-empty-hash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string skeletonPath = Path.Combine(directory, "disc.skeleton");
            string hashPath = Path.Combine(directory, "disc.hash");
            byte[] presentPayload = [1, 2, 3, 4];
            await File.WriteAllBytesAsync(skeletonPath, BuildIsoWithManifestlessFiles(presentPayload));
            string presentSha1 = Convert.ToHexString(SHA1.HashData(presentPayload)).ToLowerInvariant();
            await File.WriteAllTextAsync(hashPath, $"{presentSha1} PRESENT.BIN{Environment.NewLine}");

            SkeletonInspectionResult inspection = await new SkeletonResurrectionService().InspectAsync(
                skeletonPath,
                hashPath);

            SkeletonContentEntry empty = Assert.Single(
                inspection.Entries,
                entry => entry.Path.Equals("/CTLGM.DLL", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(0, empty.DataLength);
            Assert.Equal(SkeletonResurrectionService.EmptySha1, empty.Sha1);
            Assert.True(empty.Sha1WasInferredFromZeroLength);
            Assert.True(empty.IsEmpty);
            Assert.Equal(["/CTLGM.DLL"], inspection.EmptyFilesWithInferredSha1);
            Assert.Equal(["/MISSING.BIN"], inspection.FilesMissingFromHashManifest);

            string report = SkeletoolFixReportService.Build(
                inspection,
                new Dictionary<string, SkeletonSourceMatch>(),
                new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero));
            Assert.Contains(
                $"{SkeletonResurrectionService.EmptySha1}  CTLGM.DLL",
                report,
                StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FindsSkeletonFilesWithoutAnExactManifestEntry()
    {
        string[] skeletonFiles =
        [
            "/README.TXT",
            "/DATA/ONE.BIN",
            "/REAL.XA",
            "/EMPTY.DAT",
            "/data/one.bin"
        ];
        string[] manifestPaths =
        [
            "readme.txt",
            "DATA/ONE.BIN.XA",
            "REAL.XA",
            "SYSTEM_AREA",
            "GAP_1234"
        ];

        IReadOnlyList<string> missing = SkeletonResurrectionService.FindFilesMissingFromHashManifest(
            skeletonFiles,
            manifestPaths);

        Assert.Equal(["/DATA/ONE.BIN", "/EMPTY.DAT"], missing);
    }

    [Fact]
    public async Task MatchesNonAsciiPrimaryIdentifierBytesInHashManifest()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"skeletool-hash-encoding-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string hashPath = Path.Combine(directory, "disc.hash");
            const string sha1 = "0123456789abcdef0123456789abcdef01234567";
            string manifestPath = "ARCHIVOS/ANIMAC~1/ESTÁTI~1.ANI";
            byte[] line = Encoding.Latin1.GetBytes($"{sha1} {manifestPath}\r\n");
            Assert.Contains((byte)0xC1, line);
            await File.WriteAllBytesAsync(hashPath, line);

            IReadOnlyList<SkeletonResurrectionService.HashManifestEntry> manifest =
                await SkeletonResurrectionService.ReadHashManifestAsync(hashPath, CancellationToken.None);
            string isoName = SkeletonResurrectionService.DecodePrimaryIsoIdentifier(
                Encoding.Latin1.GetBytes("ESTÁTI~1.ANI"));
            string isoPath = "/ARCHIVOS/ANIMAC~1/" + isoName;

            Assert.Single(manifest);
            Assert.Equal(manifestPath, manifest[0].Path);
            Assert.Empty(SkeletonResurrectionService.FindFilesMissingFromHashManifest(
                [isoPath], manifest.Select(entry => entry.Path)));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SourceMatchingIgnoresUnmappedManifestEntries()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"skeletool-ignored-hash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            byte[] content = [1, 2, 3, 4, 5];
            await File.WriteAllBytesAsync(Path.Combine(directory, "unwanted.bin"), content);
            string sha1 = Convert.ToHexString(SHA1.HashData(content)).ToLowerInvariant();
            var ignored = new SkeletonContentEntry(
                "/UNWANTED.BIN",
                0,
                content.Length,
                sha1,
                null,
                SkeletonSpecialKind.UnmappedHashEntry,
                CanRestore: false);
            var inspection = new SkeletonInspectionResult(
                "disc.skeleton",
                "disc.hash",
                SkeletonImageKind.Cooked2048,
                2048,
                0,
                1,
                [ignored],
                "TEST",
                1,
                1);

            IReadOnlyDictionary<string, SkeletonSourceMatch> matches =
                await new SkeletonResurrectionService().MatchSourcesAsync(
                    inspection,
                    directory,
                    recursive: false,
                    forceRehash: true);

            Assert.Empty(matches);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static byte[] BuildIsoWithManifestlessFiles(ReadOnlySpan<byte> presentPayload)
    {
        const int sectorSize = 2048;
        const int sectors = 24;
        const uint rootLba = 20;
        const uint presentLba = 21;
        const uint missingLba = 22;
        byte[] image = new byte[sectors * sectorSize];

        Span<byte> pvd = image.AsSpan(16 * sectorSize, sectorSize);
        pvd[0] = 1;
        "CD001"u8.CopyTo(pvd[1..]);
        pvd[6] = 1;
        pvd.Slice(40, 32).Fill((byte)' ');
        "EMPTY_HASH_TEST"u8.CopyTo(pvd[40..]);
        WriteBothEndian32(pvd, 80, sectors);
        WriteDirectoryRecord(pvd, 156, rootLba, sectorSize, 0x02, [0]);

        Span<byte> terminator = image.AsSpan(17 * sectorSize, sectorSize);
        terminator[0] = 0xFF;
        "CD001"u8.CopyTo(terminator[1..]);
        terminator[6] = 1;

        Span<byte> directory = image.AsSpan((int)rootLba * sectorSize, sectorSize);
        int offset = 0;
        offset += WriteDirectoryRecord(directory, offset, rootLba, sectorSize, 0x02, [0]);
        offset += WriteDirectoryRecord(directory, offset, rootLba, sectorSize, 0x02, [1]);
        offset += WriteDirectoryRecord(directory, offset, presentLba, 0, 0x00, "CTLGM.DLL;1"u8);
        offset += WriteDirectoryRecord(directory, offset, presentLba, presentPayload.Length, 0x00, "PRESENT.BIN;1"u8);
        WriteDirectoryRecord(directory, offset, missingLba, 4, 0x00, "MISSING.BIN;1"u8);
        presentPayload.CopyTo(image.AsSpan((int)presentLba * sectorSize));
        return image;
    }

    private static int WriteDirectoryRecord(
        Span<byte> target,
        int offset,
        uint extentLba,
        int dataLength,
        byte flags,
        ReadOnlySpan<byte> identifier)
    {
        int length = 33 + identifier.Length + ((identifier.Length & 1) == 0 ? 1 : 0);
        Span<byte> record = target.Slice(offset, length);
        record.Clear();
        record[0] = checked((byte)length);
        WriteBothEndian32(record, 2, extentLba);
        WriteBothEndian32(record, 10, checked((uint)dataLength));
        record[25] = flags;
        record[28] = 1;
        record[31] = 1;
        record[32] = checked((byte)identifier.Length);
        identifier.CopyTo(record[33..]);
        return length;
    }

    private static void WriteBothEndian32(Span<byte> target, int offset, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(target.Slice(offset, 4), value);
        BinaryPrimitives.WriteUInt32BigEndian(target.Slice(offset + 4, 4), value);
    }
}
