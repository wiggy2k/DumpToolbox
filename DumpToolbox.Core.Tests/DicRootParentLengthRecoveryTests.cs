using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicRootParentLengthRecoveryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CapturedParentLengthIsCheckedDuringInitialRestoration(int mode)
    {
        using var f = await Fixture.Create(mode);
        var messages = new List<string>();
        await new SkeletonResurrectionService().ResurrectAsync(f.Inspection,
            new Dictionary<string, SkeletonSourceMatch>(), f.Output, false, activity: new Immediate(messages));
        Assert.Equal(f.Target, File.ReadAllBytes(f.Output));
        Assert.Contains(messages, m => m.Contains("DIC ROOT PARENT: The logged length matches", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("CRC32")]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    [InlineData("no capture")]
    [InlineData("no strong hash")]
    [InlineData("size")]
    [InlineData("live file")]
    [InlineData("captured root")]
    [InlineData("raw root")]
    [InlineData("zero")]
    [InlineData("55")]
    [InlineData("native endian")]
    [InlineData("unaligned native length")]
    [InlineData("partial capture")]
    public async Task RejectedEvidenceNeverChangesInput(string obstacle)
    {
        using var f = await Fixture.Create(2, obstacle);
        var i = f.Inspection;
        if (obstacle == "CRC32") i = i with { ExpectedImageCrc32 = "00000000" };
        if (obstacle == "MD5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (obstacle == "SHA-1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (obstacle == "no capture") i = i with { CompanionPaths = [] };
        if (obstacle == "no strong hash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (obstacle == "size") i = i with { SectorCount = 65 };
        if (obstacle == "live file") i = i with { Entries = [new("/PAYLOAD", 21, 2048, null, null)] };
        if (obstacle == "captured root") i = i with { DicExactMainInfoLbas = new HashSet<long> { 21 } };
        if (obstacle == "raw root") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [21] = f.Before.AsSpan(21 * 2352, 2352).ToArray() } };
        if (obstacle == "zero") i = i with { DicExactZeroSectorLbas = new HashSet<long> { 21 } };
        if (obstacle == "55") i = i with { DicFill55ExceptHeaderLbas = new HashSet<long> { 21 } };
        Assert.Null(await new DicJolietRootParentLengthRecoveryService().TryRecoverAsync(i, f.Image));
        Assert.Equal(f.Before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.root-parent-candidate"));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "root-parent-" + Guid.NewGuid().ToString("N"));
        public string Image => Path.Combine(Root, "input.bin");
        public string Output => Path.Combine(Root, "output.bin");
        public byte[] Before { get; private set; } = [];
        public byte[] Target { get; private set; } = [];
        public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public static async Task<Fixture> Create(int mode, string obstacle = "")
        {
            var f = new Fixture(); Directory.CreateDirectory(f.Root);
            byte[] cooked = Cooked(); f.Before = Encode(cooked, mode);
            Both(cooked.AsSpan(21 * 2048 + 34 + 10), 2048); f.Target = Encode(cooked, mode);
            File.WriteAllBytes(f.Image, f.Before); string target = Path.Combine(f.Root, "target.bin"); File.WriteAllBytes(target, f.Target);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var source = cooked.AsSpan(29 * 2048, 2048).ToArray();
            if (obstacle == "native endian") source[34 + 14] = 1;
            if (obstacle == "unaligned native length") Both(source.AsSpan(34 + 10), 2057);
            var captured = new byte[2352]; Iso2BinService.BuildRawSectorFromCooked(source, captured, 29, CdSectorMode.Mode1);
            CdPregapScrambleService.ScrambleSectorInPlace(captured);
            if (obstacle == "partial capture") { var partial = new byte[2352]; captured.AsSpan(0, 40).CopyTo(partial); captured = partial; }
            string log = Path.Combine(f.Root, "test_mainInfo.txt"); var text = new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n========== LBA[000029, 0x0001D]: Main Channel ==========\n");
            for (int at = 0; at < captured.Length; at += 16) text.AppendLine($"{at:X4} : " + string.Join(" ", captured.Skip(at).Take(16).Select(b => b.ToString("X2"))));
            File.WriteAllText(log, text.ToString());
            f.Inspection = new(f.Image, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                mode == 0 ? 2048 : 2352, 0, 64, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]) { CompanionPaths = [log] };
            return f;
        }
        private static byte[] Cooked()
        {
            var b = new byte[64 * 2048];
            foreach (int lba in new[] { 16, 17 })
            {
                var d = b.AsSpan(lba * 2048, 2048); d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d[1..]); d[6] = 1; Both(d[80..], 64);
                Record(d[156..], (uint)(lba == 16 ? 29 : 21), (uint)(lba == 16 ? 2048 : 4096), 0);
            }
            "%/E"u8.CopyTo(b.AsSpan(17 * 2048 + 88)); b[18 * 2048] = 255; "CD001"u8.CopyTo(b.AsSpan(18 * 2048 + 1)); b[18 * 2048 + 6] = 1;
            Record(b.AsSpan(29 * 2048), 29, 2048, 0); Record(b.AsSpan(29 * 2048 + 34), 29, 2048, 1);
            Record(b.AsSpan(21 * 2048), 21, 4096, 0); Record(b.AsSpan(21 * 2048 + 34), 21, 4096, 1); return b;
        }
        private static void Record(Span<byte> b, uint lba, uint length, byte id)
        { b[0] = 34; Both(b[2..], lba); Both(b[10..], length); b[25] = 2; b[28] = b[31] = 1; b[32] = 1; b[33] = id; }
        private static void Both(Span<byte> b, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
        private static byte[] Encode(byte[] cooked, int mode)
        {
            if (mode == 0) return cooked.ToArray(); var raw = new byte[64 * 2352];
            for (int l = 0; l < 64; l++) Iso2BinService.BuildRawSectorFromCooked(cooked.AsSpan(l * 2048, 2048), raw.AsSpan(l * 2352, 2352), l, mode == 1 ? CdSectorMode.Mode1 : CdSectorMode.Mode2Form1);
            return raw;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private sealed class Immediate(List<string> messages) : IProgress<string> { public void Report(string message) => messages.Add(message); }
}
