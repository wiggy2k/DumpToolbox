using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicCdImageJolietOnlyRecoveryTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("CRC32")]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    [InlineData("no strong hash")]
    [InlineData("folder timestamp")]
    [InlineData("file bytes")]
    [InlineData("extra file")]
    [InlineData("writer")]
    [InlineData("captured conflict")]
    public async Task OrdinarySourceLayoutNeedsEveryHashAndPreservesNativeEvidence(string obstacle)
    {
        using var f = await Fixture.Create(); var i = f.Inspection;
        if (obstacle is "CRC32" or "MD5" or "SHA-1") i = obstacle switch
        {
            "CRC32" => i with { ExpectedImageCrc32 = "00000000" },
            "MD5" => i with { ExpectedImageMd5 = new string('0', 32) },
            _ => i with { ExpectedImageSha1 = new string('0', 40) }
        };
        if (obstacle == "no strong hash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (obstacle == "folder timestamp") Directory.SetLastWriteTimeUtc(Path.Combine(f.Sources, "B"), f.Stamp.AddSeconds(1));
        if (obstacle == "file bytes") File.WriteAllBytes(Path.Combine(f.Sources, "a.txt"), [9, 9, 9]);
        if (obstacle == "extra file") File.WriteAllBytes(Path.Combine(f.Sources, "extra"), [1]);
        if (obstacle == "writer")
        {
            var bytes = File.ReadAllBytes(f.Skeleton); bytes.AsSpan(16 * 2352 + 16 + 574, 128).Clear(); File.WriteAllBytes(f.Skeleton, bytes);
        }
        if (obstacle == "captured conflict") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [24] = File.ReadAllBytes(f.Skeleton).AsSpan(24 * 2352, 2352).ToArray() } };
        var before = File.ReadAllBytes(f.Skeleton);
        var result = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(i, new Dictionary<string, SkeletonSourceMatch>(), f.Sources);
        Assert.Equal(obstacle == "none", result is not null);
        Assert.Equal(before, File.ReadAllBytes(f.Skeleton));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(f.Sources, "Z.TXT")));
        if (result is not null)
        {
            Assert.Equal(f.Target, File.ReadAllBytes(result.VerifiedImagePath));
            Assert.NotNull(result.Matches["/README.TXT"].GeneratedPayload);
            Assert.Contains("CDIMAGE Joliet-only", result.JolietUpdate.Strategy);
        }
        else Assert.Empty(Directory.GetFiles(f.Root, "cdimage-joliet-only-*.bin"));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root = Path.Combine(Path.GetTempPath(), "CdImageJolietOnly-" + Guid.NewGuid().ToString("N"));
        public string Skeleton = "", Sources = "";
        public DateTime Stamp = new(2023, 10, 31, 12, 34, 56, DateTimeKind.Utc);
        public byte[] Target = [];
        public SkeletonInspectionResult Inspection = null!;
        public static async Task<Fixture> Create()
        {
            var f = new Fixture(); f.Sources = Path.Combine(f.Root, "files"); f.Skeleton = Path.Combine(f.Root, "skeleton.bin");
            Directory.CreateDirectory(Path.Combine(f.Sources, "B"));
            foreach (var (name, bytes) in new (string, byte[])[] { ("Z.TXT", [1, 2]), ("a.txt", [3, 4, 5]), ("B/leaf.dat", [6]) })
            { string path = Path.Combine(f.Sources, name); File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, f.Stamp.AddDays(-1)); }
            Directory.SetLastWriteTimeUtc(Path.Combine(f.Sources, "B"), f.Stamp);
            var pages = Enumerable.Range(0, 32).Select(_ => new byte[2048]).ToArray();
            byte[] Record(uint extent, uint length, bool directory, byte[] id, DateTime stamp)
            {
                var b = new byte[33 + id.Length + (id.Length % 2 == 0 ? 1 : 0)]; b[0] = (byte)b.Length;
                Both(b, 2, extent); Both(b, 10, length); b[18] = (byte)(stamp.Year - 1900); b[19] = (byte)stamp.Month; b[20] = (byte)stamp.Day;
                b[21] = (byte)stamp.Hour; b[22] = (byte)stamp.Minute; b[23] = (byte)stamp.Second; b[25] = directory ? (byte)2 : (byte)0;
                b[28] = b[31] = 1; b[32] = (byte)id.Length; id.CopyTo(b, 33); return b;
            }
            byte[] Name(string name) => Encoding.BigEndianUnicode.GetBytes(name);
            void Records(int lba, params byte[][] records) { int at = 0; foreach (var b in records) { b.CopyTo(pages[lba], at); at += b.Length; } }
            for (int lba = 16; lba <= 18; lba++) { pages[lba][0] = lba == 16 ? (byte)1 : lba == 17 ? (byte)2 : (byte)255; "CD001"u8.CopyTo(pages[lba].AsSpan(1)); pages[lba][6] = 1; }
            Both(pages[16], 80, 30); Both(pages[17], 80, 30); Both(pages[16], 132, 10); Both(pages[17], 132, 20);
            "CDIMAGE 2.52 (test)"u8.CopyTo(pages[16].AsSpan(574)); "%/E"u8.CopyTo(pages[17].AsSpan(88));
            Record(26, 112, true, [0], f.Stamp).CopyTo(pages[16], 156);
            Record(24, 192, true, [0], f.Stamp).CopyTo(pages[17], 156);
            foreach (var (desc, little, big) in new[] { (16, 21u, 22u), (17, 19u, 20u) })
            { BinaryPrimitives.WriteUInt32LittleEndian(pages[desc].AsSpan(140), little); BinaryPrimitives.WriteUInt32BigEndian(pages[desc].AsSpan(148), big); }
            // Fixed two-node path tables; no synthesis helper is reused.
            pages[19][0] = pages[20][0] = 1; pages[19][2] = pages[20][5] = 24; pages[19][6] = pages[20][7] = 1;
            pages[19][10] = pages[20][10] = 2; pages[19][12] = pages[20][15] = 25; pages[19][16] = pages[20][17] = 1;
            pages[19][19] = pages[20][19] = (byte)'B';
            pages[21][0] = pages[22][0] = 1; pages[21][2] = pages[22][5] = 26; pages[21][6] = pages[22][7] = 1;
            Records(26, Record(26, 112, true, [0], f.Stamp), Record(26, 112, true, [1], f.Stamp), Record(23, 201, false, "README.TXT"u8.ToArray(), f.Stamp));
            string stub = "This disc contains Unicode file names and requires an operating system\r\nthat supports the ISO-9660 \"Joliet\" CD-ROM file system specification\r\nsuch as Microsoft Windows 95 or Microsoft Windows NT 4.0.\r\n";
            Encoding.ASCII.GetBytes(stub).CopyTo(pages[23], 0);
            Records(24, Record(24, 192, true, [0], f.Stamp), Record(24, 192, true, [1], f.Stamp), Record(25, 118, true, Name("B"), f.Stamp), Record(27, 2, false, Name("Z.TXT"), f.Stamp.AddDays(-1)), Record(28, 3, false, Name("a.txt"), f.Stamp.AddDays(-1)));
            Records(25, Record(25, 118, true, [0], f.Stamp), Record(24, 192, true, [1], f.Stamp), Record(29, 1, false, Name("leaf.dat"), f.Stamp.AddDays(-1)));
            pages[27][0] = 1; pages[27][1] = 2; pages[28][0] = 3; pages[28][1] = 4; pages[28][2] = 5; pages[29][0] = 6;
            byte[] Raw() { var b = new byte[32 * 2352]; for (int n = 0; n < 32; n++) SkeletonResurrectionService.BuildMode1Sector(n, pages[n], b.AsSpan(n * 2352, 2352)); return b; }
            f.Target = Raw(); string target = Path.Combine(f.Root, "target.bin"); File.WriteAllBytes(target, f.Target);
            foreach (int n in new[] { 19, 20, 23, 24, 25, 27, 28, 29 }) pages[n].AsSpan().Clear();
            File.WriteAllBytes(f.Skeleton, Raw()); var h = await new HashCalculationService().CalculateAsync(target, new());
            f.Inspection = new(f.Skeleton, "", SkeletonImageKind.Raw2352, 2352, 0, 32, [new("/README.TXT", 23, 201, null, null)], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                h.Hashes["CRC32"], h.Hashes["MD5"], h.Hashes["SHA-1"], []);
            return f;
        }
        private static void Both(byte[] b, int at, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), value); BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at + 4), value); }
        public void Dispose()
        {
            string prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(Root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Fixture cleanup outside temp");
            Directory.Delete(Root, true);
        }
    }
}
