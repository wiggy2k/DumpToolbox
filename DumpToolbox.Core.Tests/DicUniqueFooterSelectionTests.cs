using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicUniqueFooterSelectionTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SoleFooterFinishesTheInitialRebuild(int mode)
    {
        using var f = await Fixture.Create(mode);
        var messages = new List<string>();
        await new SkeletonResurrectionService().ResurrectAsync(f.Inspection, f.Matches, f.Output, false,
            activity: new InlineProgress(messages.Add));
        Assert.Equal(f.Target, await File.ReadAllBytesAsync(f.Output));
        Assert.Contains(messages, s => s.StartsWith("DIC FOOTER: The log-selected layout matches", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, s => s.StartsWith("EOF slack trial", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("CRC32")]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    [InlineData("wrong writer")]
    [InlineData("wrong size")]
    [InlineData("not unique")]
    [InlineData("occupied")]
    [InlineData("capture")]
    [InlineData("partial capture")]
    [InlineData("no target")]
    public async Task UnprovenOrConflictingChoicesKeepOriginalImage(string obstacle)
    {
        using var f = await Fixture.Create(1, obstacle);
        var i = f.Inspection;
        if (obstacle == "CRC32") i = i with { ExpectedImageCrc32 = "00000000" };
        if (obstacle == "MD5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (obstacle == "SHA-1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (obstacle == "wrong size") i = i with { SectorCount = 65 };
        if (obstacle == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 63 } };
        if (obstacle == "no target") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (obstacle == "partial capture")
        {
            var sector = f.Baseline.AsSpan(63 * 2352, 2352).ToArray(); CdPregapScrambleService.ScrambleSectorInPlace(sector);
            var captured = new byte[2352]; sector.AsSpan(0, 2320).CopyTo(captured.AsSpan(32));
            var sb = new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n========== LBA[000063, 0x0003f]: Main Channel ==========\n");
            for (int at = 0; at < captured.Length; at += 16)
                sb.AppendLine($"{at:X4} : " + string.Join(" ", captured.AsSpan(at, Math.Min(16, captured.Length - at)).ToArray().Select(b => b.ToString("X2"))));
            string log = Path.Combine(f.Root, "test_mainInfo.txt"); await File.WriteAllTextAsync(log, sb.ToString());
            i = i with { CompanionPaths = [log] };
        }
        Assert.Null(await new DicDonorImageService().TryRecoverUniqueFooterBeforeEofAsync(i, f.Skeleton, null, default));
        Assert.Equal(f.Baseline, await File.ReadAllBytesAsync(f.Skeleton));
        Assert.Empty(Directory.GetFiles(f.Root, "*.unique-footer-candidate"));
    }

    private sealed class InlineProgress(Action<string> action) : IProgress<string>
    { public void Report(string value) => action(value); }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "unique-footer-" + Guid.NewGuid().ToString("N"));
        public string Skeleton => Path.Combine(Root, "input.bin");
        public string Output => Path.Combine(Root, "output.bin");
        public byte[] Baseline { get; private set; } = [];
        public byte[] Target { get; private set; } = [];
        public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public Dictionary<string, SkeletonSourceMatch> Matches { get; private set; } = [];
        public static async Task<Fixture> Create(int mode, string obstacle = "")
        {
            var f = new Fixture(); Directory.CreateDirectory(f.Root);
            int fileLba = obstacle == "not unique" ? 61 : obstacle == "occupied" ? 63 : 62;
            var cooked = Cooked(fileLba, obstacle == "wrong writer"); f.Baseline = Encode(cooked, mode);
            CeQuadratFooterCodec.BuildTextPayload(63).CopyTo(cooked, 63 * 2048); f.Target = Encode(cooked, mode);
            await File.WriteAllBytesAsync(f.Skeleton, f.Baseline);
            string target = Path.Combine(f.Root, "target.bin"); await File.WriteAllBytesAsync(target, f.Target);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            byte[] payload = Enumerable.Repeat((byte)0x5A, 2048).ToArray(); string source = Path.Combine(f.Root, "LIVE.BIN");
            await File.WriteAllBytesAsync(source, payload); string sha = Convert.ToHexString(SHA1.HashData(payload));
            var entry = new SkeletonContentEntry("/LIVE.BIN", (uint)fileLba, 2048, sha, null, RequiresSource: true);
            f.Inspection = new(f.Skeleton, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                mode == 0 ? 2048 : 2352, 0, 64, [entry], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                h.Hashes["CRC32"], h.Hashes["MD5"], h.Hashes["SHA-1"]);
            f.Matches[entry.Path] = new(entry, source, sha, false, "ordinary file"); return f;
        }
        private static byte[] Cooked(int fileLba, bool wrongWriter)
        {
            var cooked = new byte[64 * 2048];
            var pvd = cooked.AsSpan(16 * 2048, 2048); pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
            Both(pvd[80..], 64); pvd[120] = pvd[123] = pvd[124] = pvd[127] = 1; pvd[129] = pvd[130] = 8;
            Encoding.ASCII.GetBytes(wrongWriter ? "OTHER" : "CeQuadrat WinOnCD").CopyTo(pvd[446..]); Record(pvd[156..], 18, 2, [0]);
            var end = cooked.AsSpan(17 * 2048, 2048); end[0] = 255; "CD001"u8.CopyTo(end[1..]); end[6] = 1;
            var dir = cooked.AsSpan(18 * 2048, 2048); Record(dir, 18, 2, [0]); Record(dir[34..], 18, 2, [1]);
            Record(dir[68..], (uint)fileLba, 0, "LIVE.BIN;1"u8.ToArray()); cooked.AsSpan(fileLba * 2048, 2048).Fill(0x5A);
            return cooked;
        }
        private static void Record(Span<byte> b, uint lba, byte flags, byte[] id)
        {
            b[0] = (byte)(33 + id.Length + (id.Length % 2 == 0 ? 1 : 0)); Both(b[2..], lba); Both(b[10..], 2048);
            b[25] = flags; b[28] = b[31] = 1; b[32] = (byte)id.Length; id.CopyTo(b[33..]);
        }
        private static void Both(Span<byte> b, uint n)
        { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
        private static byte[] Encode(byte[] cooked, int mode)
        {
            if (mode == 0) return cooked.ToArray(); var raw = new byte[64 * 2352];
            for (int lba = 0; lba < 64; lba++) Iso2BinService.BuildRawSectorFromCooked(cooked.AsSpan(lba * 2048, 2048),
                raw.AsSpan(lba * 2352, 2352), lba, mode == 1 ? CdSectorMode.Mode1 : CdSectorMode.Mode2Form1);
            return raw;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
