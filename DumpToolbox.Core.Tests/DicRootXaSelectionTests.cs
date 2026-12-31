using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicRootXaSelectionTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task LoggedBridgeRootIsVerifiedBeforeUnrelatedEofTrials(int mode, bool branded)
    {
        using var f = await Fixture.Create(mode, branded);
        var messages = new List<string>();
        await new SkeletonResurrectionService().ResurrectAsync(f.Inspection, new Dictionary<string, SkeletonSourceMatch>(),
            f.Output, false, activity: new InlineProgress(messages.Add));
        Assert.Equal(f.Target, await File.ReadAllBytesAsync(f.Output));
        Assert.Contains(messages, s => s.Contains("EOF slack trials skipped", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, s => s.StartsWith("EOF slack trial [Family", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("CRC32")]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    public async Task EverySuppliedHashIsRequired(string hash)
    {
        using var f = await Fixture.Create(2);
        var i = hash switch
        {
            "CRC32" => f.Inspection with { ExpectedImageCrc32 = "00000000" },
            "MD5" => f.Inspection with { ExpectedImageMd5 = new string('0', 32) },
            _ => f.Inspection with { ExpectedImageSha1 = new string('0', 40) }
        };
        Assert.Null(await new DicRootXaRecoveryService().TryRecoverAsync(i, f.Skeleton));
        Assert.Equal(f.Baseline, await File.ReadAllBytesAsync(f.Skeleton));
    }

    [Theory]
    [InlineData("primary")]
    [InlineData("file")]
    [InlineData("captured")]
    [InlineData("partial capture")]
    [InlineData("raw capture")]
    [InlineData("zero")]
    [InlineData("55")]
    [InlineData("length")]
    public async Task ConflictingEvidenceOrGeometryIsNotOverwritten(string conflict)
    {
        using var f = await Fixture.Create(1);
        var i = f.Inspection;
        if (conflict == "primary")
        {
            var bytes = f.Baseline.ToArray(); Both(bytes.AsSpan(16 * 2352 + 16 + 158), 20);
            await File.WriteAllBytesAsync(f.Skeleton, bytes);
        }
        if (conflict == "file") i = i with { Entries = [new("/DATA", 20, 2048, null, null)] };
        if (conflict == "captured") i = i with { DicExactMainInfoLbas = new HashSet<long> { 20 } };
        if (conflict == "partial capture")
        {
            string log = Path.Combine(f.Root, "test_mainInfo.txt");
            var captured = new byte[2352]; var sector = f.Baseline.AsSpan(20 * 2352, 2352).ToArray();
            CdPregapScrambleService.ScrambleSectorInPlace(sector);
            sector.AsSpan(0, 2320).CopyTo(captured.AsSpan(32));
            var text = new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n========== LBA[000020, 0x00014]: Main Channel ==========\n");
            for (int at = 0; at < captured.Length; at += 16)
                text.AppendLine($"{at:X4} : " + string.Join(" ", captured.AsSpan(at, Math.Min(16, captured.Length - at)).ToArray().Select(b => b.ToString("X2"))));
            await File.WriteAllTextAsync(log, text.ToString()); i = i with { CompanionPaths = [log] };
        }
        if (conflict == "raw capture") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [20] = f.Baseline.AsSpan(20 * 2352, 2352).ToArray() } };
        if (conflict == "zero") i = i with { DicExactZeroSectorLbas = new HashSet<long> { 20 } };
        if (conflict == "55") i = i with { DicFill55ExceptHeaderLbas = new HashSet<long> { 20 } };
        if (conflict == "length") i = i with { SectorCount = i.SectorCount + 1 };
        var before = await File.ReadAllBytesAsync(f.Skeleton);
        Assert.Null(await new DicRootXaRecoveryService().TryRecoverAsync(i, f.Skeleton));
        Assert.Equal(before, await File.ReadAllBytesAsync(f.Skeleton));
    }

    private sealed class InlineProgress(Action<string> action) : IProgress<string>
    {
        public void Report(string value) => action(value);
    }
    private static void Both(Span<byte> bytes, uint n)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, n); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], n);
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "root-xa-selection-" + Guid.NewGuid().ToString("N"));
        public string Skeleton => Path.Combine(Root, "input.bin");
        public string Output => Path.Combine(Root, "output.bin");
        public byte[] Target { get; private set; } = [];
        public byte[] Baseline { get; private set; } = [];
        public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public static async Task<Fixture> Create(int mode, bool branded = true)
        {
            var f = new Fixture(); Directory.CreateDirectory(f.Root);
            byte[] cooked = new byte[40 * 2048];
            void Descriptor(int lba, byte type, uint root)
            {
                var b = cooked.AsSpan(lba * 2048, 2048); b[0] = type; "CD001"u8.CopyTo(b[1..]); b[6] = 1;
                "CD-RTOS CD-BRIDGE"u8.CopyTo(b[8..]); if (branded) "EASY CD CREATOR 4.2 (285)"u8.CopyTo(b[574..]);
                Both(b[80..], 40); Record(b[156..], root, 0, null); if (type == 2) "%/E"u8.CopyTo(b[88..]);
            }
            Descriptor(16, 1, 19); Descriptor(17, 2, 20);
            Record(cooked.AsSpan(19 * 2048), 19, 0, 255); Record(cooked.AsSpan(19 * 2048 + 48), 19, 1, 255);
            Record(cooked.AsSpan(20 * 2048), 20, 0, branded ? (byte)204 : (byte)255);
            Record(cooked.AsSpan(20 * 2048 + 48), 20, 1, branded ? (byte)204 : (byte)255);
            f.Baseline = Encode(cooked, mode);
            cooked[20 * 2048 + 42] = 87; cooked[20 * 2048 + 90] = 87;
            f.Target = Encode(cooked, mode);
            await File.WriteAllBytesAsync(f.Skeleton, f.Baseline);
            string target = Path.Combine(f.Root, "target.bin"); await File.WriteAllBytesAsync(target, f.Target);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            f.Inspection = new(f.Skeleton, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                mode == 0 ? 2048 : 2352, 0, 40, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                h.Hashes["CRC32"], h.Hashes["MD5"], h.Hashes["SHA-1"]);
            return f;
        }
        private static void Record(Span<byte> b, uint lba, byte id, byte? xa)
        {
            b[0] = (byte)(xa is null ? 34 : 48); Both(b[2..], lba); Both(b[10..], 2048);
            b[25] = 2; b[32] = 1; b[33] = id;
            if (xa is byte n) { b[40] = (byte)'X'; b[41] = (byte)'A'; b[42] = n; }
        }
        private static byte[] Encode(byte[] cooked, int mode)
        {
            if (mode == 0) return cooked.ToArray();
            byte[] raw = new byte[40 * 2352];
            for (int lba = 0; lba < 40; lba++)
                Iso2BinService.BuildRawSectorFromCooked(cooked.AsSpan(lba * 2048, 2048), raw.AsSpan(lba * 2352, 2352), lba,
                    mode == 1 ? CdSectorMode.Mode1 : CdSectorMode.Mode2Form1);
            return raw;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
