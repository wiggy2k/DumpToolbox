using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class RedumperAssociatedFileTests
{
    [Theory]
    [InlineData(0, false, true, false, false, false)]
    [InlineData(1, false, true, false, false, false)]
    [InlineData(2, true, true, false, false, false)]
    [InlineData(1, true, false, false, false, false)]
    [InlineData(1, false, false, true, false, false)]
    [InlineData(2, true, true, true, false, false)]
    [InlineData(1, true, false, false, true, false)]
    [InlineData(2, false, true, false, true, false)]
    [InlineData(1, false, true, false, false, true)]
    [InlineData(2, true, false, true, false, true)]
    [InlineData(1, false, true, true, false, true)]
    public async Task RepeatedPathHashesRetainSeparateAssociatedAndDataRecords(int mode, bool reverseHashes,
        bool associatedFirst, bool sameLength, bool folder, bool changedResource)
    {
        string root = Path.Combine(Path.GetTempPath(), "redumper-associated-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            byte[] resource = [9, 8, 7, 6], data = sameLength ? [1, 2, 3, 4] : [1, 2, 3, 4, 5, 6, 7];
            var pages = Enumerable.Range(0, 24).Select(_ => new byte[2048]).ToArray();
            var p = pages[16]; p[0] = 1; "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1;
            "TEST"u8.CopyTo(p.AsSpan(40)); Both(p.AsSpan(80), 24); p[120] = p[123] = p[124] = p[127] = 1; p[129] = p[130] = 8;
            Record(p.AsSpan(156), 20, 2048, 2, [0]);
            pages[17][0] = 255; "CD001"u8.CopyTo(pages[17].AsSpan(1)); pages[17][6] = 1;
            int at = Record(pages[20], 20, 2048, 2, [0]); at += Record(pages[20].AsSpan(at), 20, 2048, 2, [1]);
            foreach (bool associated in associatedFirst ? new[] { true, false } : new[] { false, true })
                at += Record(pages[20].AsSpan(at), associated ? 21u : 22u, (uint)(associated ? resource.Length : data.Length),
                    associated ? (byte)4 : (byte)0, "FILE.BIN;1"u8.ToArray());
            resource.CopyTo(pages[21], 0); data.CopyTo(pages[22], 0);
            byte[] target = Image(pages, mode); string targetPath = Path.Combine(root, "target.bin"); File.WriteAllBytes(targetPath, target);
            byte[] donor = target.ToArray(); if (changedResource)
            {
                int resourceOffset = 21 * (mode == 0 ? 2048 : 2352) + (mode == 0 ? 0 : mode == 1 ? 16 : 24);
                if (sameLength && mode == 1) data.CopyTo(donor, resourceOffset);
                else donor[resourceOffset] ^= 1;
            }
            string source = Path.Combine(root, "source.bin"); File.WriteAllBytes(source, donor);
            var erased = pages.Select(b => b.ToArray()).ToArray(); Array.Clear(erased[21]); Array.Clear(erased[22]);
            string skeleton = Path.Combine(root, "disc.skeleton"), hash = Path.Combine(root, "disc.hash"), output = Path.Combine(root, "rebuilt.bin");
            File.WriteAllBytes(skeleton, Image(erased, mode));
            string resourceSha = Convert.ToHexString(SHA1.HashData(resource)).ToLowerInvariant(), dataSha = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
            var lines = new[] { resourceSha + " /FILE.BIN", dataSha + " /FILE.BIN" }; if (reverseHashes) Array.Reverse(lines); File.WriteAllLines(hash, lines);
            var h = await new HashCalculationService().CalculateAsync(targetPath, new()); File.WriteAllText(Path.Combine(root, "disc.log"),
                $"<rom name=\"disc.bin\" size=\"{target.Length}\" crc=\"{h.Hashes["CRC32"]}\" md5=\"{h.Hashes["MD5"]}\" sha1=\"{h.Hashes["SHA-1"]}\" />");
            var svc = new SkeletonResurrectionService(); var i = await svc.InspectAsync(skeleton, hash);
            Assert.Equal(2, i.Entries.Count); var fork = Assert.Single(i.Entries, e => (e.IsoFileFlags & 4) != 0);
            var normal = Assert.Single(i.Entries, e => (e.IsoFileFlags & 4) == 0);
            Assert.Equal("/FILE.BIN", fork.IsoOriginalPath); Assert.Equal(21u, fork.ExtentLba); Assert.Equal(resource.Length, fork.DataLength);
            Assert.Equal("/FILE.BIN", normal.Path); Assert.Equal(22u, normal.ExtentLba); Assert.Equal(data.Length, normal.DataLength);
            Assert.NotEqual(fork.Path, normal.Path); Assert.Equal(2, fork.RedumperSha1Candidates!.Count);
            IReadOnlyDictionary<string, SkeletonSourceMatch> matches;
            if (folder)
            {
                string files = Path.Combine(root, "files"); Directory.CreateDirectory(files);
                File.WriteAllBytes(Path.Combine(files, "resource.bin"), resource); File.WriteAllBytes(Path.Combine(files, "data.bin"), data);
                matches = await svc.MatchSourcesAsync(i, files, true, true, false);
            }
            else matches = await svc.MatchSourceImageAsync(i, source, useHistoryDatabase: false);
            if (changedResource)
            {
                File.WriteAllBytes(output, [7, 8, 9]);
                if (matches.ContainsKey(fork.Path))
                    await Assert.ThrowsAsync<InvalidDataException>(() => svc.ResurrectAsync(i, matches, output, false));
                else await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ResurrectAsync(i, matches, output, false));
                Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(output));
            }
            else
            {
                Assert.Equal(2, matches.Count); Assert.Equal(resourceSha, matches[fork.Path].Entry.Sha1, ignoreCase: true);
                Assert.Equal(dataSha, matches[normal.Path].Entry.Sha1, ignoreCase: true);
                await svc.ResurrectAsync(i, matches, output, false); Assert.Equal(target, File.ReadAllBytes(output));
            }
            Assert.Equal(donor, File.ReadAllBytes(source)); Assert.Empty(Directory.GetFiles(root, "*.partial"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Both(Span<byte> b, uint n)
    { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
    private static int Record(Span<byte> b, uint lba, uint length, byte flags, byte[] id)
    {
        int n = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0); b[0] = (byte)n; Both(b[2..], lba); Both(b[10..], length);
        b[25] = flags; b[28] = b[31] = 1; b[32] = (byte)id.Length; id.CopyTo(b[33..]); return n;
    }
    private static byte[] Image(byte[][] pages, int mode)
    {
        if (mode == 0) return pages.SelectMany(p => p).ToArray();
        var bytes = new byte[pages.Length * 2352];
        for (int n = 0; n < pages.Length; n++)
            if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, pages[n], bytes.AsSpan(n * 2352, 2352));
            else SkeletonResurrectionService.BuildMode2Form1Sector(n, pages[n], 0, 0, 8, 0, bytes.AsSpan(n * 2352, 2352));
        return bytes;
    }
}
