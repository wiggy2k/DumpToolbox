using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicDonorOnlyRecoveryTests
{
    [Fact]
    public async Task MatchingDigestsCannotOverrideWrongLoggedImageLength()
    {
        using var f = await PayloadFixture.Create(1);
        var i = f.Inspection with { SectorCount = f.Inspection.SectorCount + 1,
            ExpectedImageCrc32 = f.Baseline.Hashes["CRC32"], ExpectedImageMd5 = f.Baseline.Hashes["MD5"],
            ExpectedImageSha1 = f.Baseline.Hashes["SHA-1"] };
        var result = await new DicRebuildRecoveryService().TryRecoverAsync(i,
            new(f.Image, 0, 1, f.Before.Length), f.Matches, "", f.Current, false, f.Baseline);
        Assert.False(result);
        Assert.Equal(f.Before, File.ReadAllBytes(f.Image));
    }

    [Theory]
    [InlineData(1, false)][InlineData(2, false)]
    [InlineData(1, true)][InlineData(2, true)]
    public async Task BlankOptionalFolderUsesSharedFileRebuildAndEveryTargetHash(int mode, bool wrongHash)
    {
        using var f = await PayloadFixture.Create(mode);
        var i = wrongHash ? f.Inspection with { ExpectedImageMd5 = new string('0', 32) } : f.Inspection;
        string donor = Path.Combine(f.Root, "donor.bin");
        byte[] source = File.ReadAllBytes(donor); var messages = new List<string>();
        bool? result = await new DicRebuildRecoveryService().TryRecoverAsync(i,
            new(f.Image, f.Matches.Count, 0, f.Before.Length), f.Matches, "", f.Current, false, f.Baseline,
            new Sink(messages), donorImagePath: donor);
        Assert.True(result == !wrongHash, string.Join(Environment.NewLine, messages));
        Assert.Equal(wrongHash ? f.Before : f.Target, File.ReadAllBytes(f.Image));
        Assert.Equal(source, File.ReadAllBytes(donor));
        Assert.Empty(Directory.GetDirectories(f.Root, "*.donor-files-*"));
        Assert.Contains(messages, s => s.StartsWith("DIC DONOR: No source-files folder"));
        if (!wrongHash) Assert.Contains(messages, s => s.Contains("Shared DIC rebuilding matched every supplied target hash"));
    }

    [Fact]
    public async Task BlankOptionalFolderWithoutDonorDoesNotReachPathDependentNamespaceStages()
    {
        using var f = await DicJolietRecordOnlyRecoveryTests.Fixture.Create(1, separate: true);
        var messages = new List<string>();
        var result = await new DicRebuildRecoveryService().TryRecoverAsync(f.Inspection,
            new(f.Image, f.Matches.Count, 0, f.Before.Length), f.Matches, "", f.Current, false, f.Baseline, new Sink(messages));
        Assert.False(result);
        Assert.Equal(f.Before, File.ReadAllBytes(f.Image));
        Assert.Contains(messages, s => s.Contains("skipping stages that require a complete ordinary-file tree"));
    }

    private sealed class Sink(List<string> messages) : IProgress<string>
    {
        public void Report(string value) => messages.Add(value);
    }

    // A hand-built ISO9660-only donor isolates the adapter's evidence contract
    // from unrelated formatter-specific directory-layout candidates.
    private sealed class PayloadFixture : IDisposable
    {
        public string Root = Path.Combine(Path.GetTempPath(), "DicDonorOnly-" + Guid.NewGuid().ToString("N"));
        public string Image = "", Sources = "";
        public byte[] Before = [], Target = [];
        public SkeletonInspectionResult Inspection = null!;
        public Dictionary<string, SkeletonSourceMatch> Matches = [];
        public HashCalculationResult Baseline = null!;
        public DicJolietNameUpdateResult Current = new(false, 0, 0, 0, "ISO9660 only", []);
        public static async Task<PayloadFixture> Create(int mode)
        {
            var f = new PayloadFixture(); Directory.CreateDirectory(f.Root);
            f.Image = Path.Combine(f.Root, "baseline.bin");
            byte[] data = [1, 2, 3, 4];
            var pages = Enumerable.Range(0, 24).Select(_ => new byte[2048]).ToArray();
            var pvd = pages[16]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            pvd.AsSpan(40, 32).Fill(32); "TARGET"u8.CopyTo(pvd.AsSpan(40));
            Both(pvd.AsSpan(80), 24); pvd[120] = pvd[123] = pvd[124] = pvd[127] = 1; pvd[129] = pvd[130] = 8;
            Record(pvd.AsSpan(156), 20, 2048, true, [0]);
            pages[17][0] = 255; "CD001"u8.CopyTo(pages[17].AsSpan(1)); pages[17][6] = 1;
            int at = Record(pages[20], 20, 2048, true, [0]);
            at += Record(pages[20].AsSpan(at), 20, 2048, true, [1]);
            Record(pages[20].AsSpan(at), 21, 4, false, "FILE.BIN;1"u8.ToArray());
            data.CopyTo(pages[21], 0); f.Target = Raw(pages, mode);
            File.WriteAllBytes(Path.Combine(f.Root, "target.bin"), f.Target);
            var donorPages = pages.Select(p => p.ToArray()).ToArray(); donorPages[16][40] = (byte)'S';
            File.WriteAllBytes(Path.Combine(f.Root, "donor.bin"), Raw(donorPages, mode));
            pages[21].AsSpan().Clear(); f.Before = Raw(pages, mode); File.WriteAllBytes(f.Image, f.Before);
            string log = Path.Combine(f.Root, "disc_volDesc.txt"); File.WriteAllText(log, "ISO9660-only payload fixture\n");
            var entry = new SkeletonContentEntry("/FILE.BIN", 21, 4, Convert.ToHexString(SHA1.HashData(data)), null,
                RequiresSource: true, IsoOriginalPath: "/FILE.BIN");
            var wanted = await new HashCalculationService().CalculateAsync(Path.Combine(f.Root, "target.bin"), new());
            f.Baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
            f.Inspection = new(f.Image, log, SkeletonImageKind.Raw2352, 2352, 0, 24, [entry], "TARGET", 0, 0,
                SkeletonSourceKind.DiscImageCreator, wanted.Hashes["CRC32"], wanted.Hashes["MD5"], wanted.Hashes["SHA-1"], [log]);
            return f;
        }
        private static void Both(Span<byte> bytes, uint value)
        { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
        private static int Record(Span<byte> bytes, uint extent, uint size, bool directory, byte[] name)
        {
            int length = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); bytes[0] = (byte)length;
            Both(bytes[2..], extent); Both(bytes[10..], size); bytes[18] = 98; bytes[19] = bytes[20] = 1;
            bytes[25] = directory ? (byte)2 : (byte)0; bytes[28] = bytes[31] = 1; bytes[32] = (byte)name.Length; name.CopyTo(bytes[33..]); return length;
        }
        private static byte[] Raw(byte[][] pages, int mode)
        {
            var image = new byte[pages.Length * 2352];
            for (int lba = 0; lba < pages.Length; lba++)
                if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, pages[lba], image.AsSpan(lba * 2352, 2352));
                else SkeletonResurrectionService.BuildMode2Form1Sector(lba, pages[lba], 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352));
            return image;
        }
        public void Dispose()
        {
            string prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(Root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Fixture cleanup outside temp");
            Directory.Delete(Root, true);
        }
    }
}
