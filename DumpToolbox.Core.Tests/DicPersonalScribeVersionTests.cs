using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicPersonalScribeVersionTests
{
    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "patch")][InlineData(2, "md5-only")][InlineData(1, "sha1-only")]
    [InlineData(1, "crc")][InlineData(2, "md5")][InlineData(1, "sha1")]
    [InlineData(1, "no-strong")][InlineData(2, "bad-hash")]
    [InlineData(1, "size")][InlineData(2, "source-kind")][InlineData(1, "base")]
    [InlineData(1, "identity")][InlineData(2, "no-native")][InlineData(1, "pvd-bytes")]
    [InlineData(1, "capture")][InlineData(2, "raw-override")][InlineData(1, "zero")]
    [InlineData(1, "fill")][InlineData(2, "partial")][InlineData(1, "live")]
    [InlineData(1, "nonzero")][InlineData(2, "header")][InlineData(2, "xa-copy")]
    [InlineData(1, "reserved")][InlineData(2, "ecc")][InlineData(1, "block")]
    [InlineData(2, "qfault")][InlineData(1, "no-edc")][InlineData(2, "no-edc")]
    [InlineData(1, "cancel")]
    public async Task BoundedVersionFieldNeedsNativeIdentityProtectedDestinationAndEveryHash(int mode, string test)
    {
        using var f = new Fixture(mode); await f.Prepare(test == "patch" ? "4.5a" : "3.7");
        var i = f.Inspection;
        if (test == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
        if (test == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (test == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (test == "md5-only") i = i with { ExpectedImageSha1 = null };
        if (test == "sha1-only") i = i with { ExpectedImageMd5 = null };
        if (test == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (test == "bad-hash") i = i with { ExpectedImageSha1 = "not a SHA1" };
        if (test == "size") i = i with { SectorCount = i.SectorCount + 1 };
        if (test == "source-kind") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        if (test == "base") i = i with { BaseLba = 1 };
        if (test == "identity") f.Mutate(16, b => b[f.User + 8] = (byte)'X');
        if (test == "no-native") i = i with { CompanionPaths = [] };
        if (test == "pvd-bytes") f.Mutate(16, b => b[f.User + 70] ^= 1);
        if (test == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 15 } };
        if (test == "raw-override") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [15] = f.Frame(15) } };
        if (test == "zero") i = i with { DicExactZeroSectorLbas = new HashSet<long> { 15 } };
        if (test == "fill") i = i with { DicFill55ExceptHeaderLbas = new HashSet<long> { 15 } };
        if (test == "partial") f.CapturePartial();
        if (test == "live") i = i with { Entries = [new("/live.bin", 15, 1, null, null)] };
        if (test == "nonzero") f.Mutate(15, b => b[f.User] = 1);
        if (test == "header") f.Mutate(15, b => b[12] ^= 1, false);
        if (test == "xa-copy") f.Mutate(15, b => b[16] ^= 1, false);
        if (test == "reserved") f.Mutate(15, b => b[2068] = 1, false);
        if (test == "ecc") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { 15 } };
        if (test == "block") i = i with { DicBlockIndicatorLbas = new HashSet<long> { 15 } };
        if (test is "qfault" or "no-edc")
        {
            i = test == "qfault" ? i with { DicMode2Form1QFaultLbas = new HashSet<long> { 15 } } : i with { NoEdcLbas = new HashSet<long> { 15 } };
            foreach (string file in new[] { f.Image, f.Target })
            {
                var bytes = File.ReadAllBytes(file);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(bytes.AsSpan(15 * 2352, 2352), test == "qfault");
                SkeletonResurrectionService.ApplyDicFinalSectorRecipes(i, 15, bytes.AsSpan(15 * 2352, 2352));
                File.WriteAllBytes(file, bytes);
            }
            i = await f.Expected(i);
        }
        byte[] original = File.ReadAllBytes(f.Image); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var service = new DicPersonalScribeRecoveryService(); var messages = new List<string>();
        bool success = test is "direct" or "shared" or "patch" or "md5-only" or "sha1-only" or "qfault" or "no-edc";
        using var stop = new CancellationTokenSource();
        var progress = new Inline(s => { messages.Add(s); if (test == "cancel" && s.StartsWith("PERSONAL SCRIBE:")) stop.Cancel(); });
        if (test == "shared")
        {
            bool? matched = await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 0, 0, baseline.FileLength), new Dictionary<string, SkeletonSourceMatch>(), "",
                new(false, 0, 0, 0, "no Joliet", []), false, baseline, progress);
            Assert.True(matched, string.Join(" | ", messages));
            Assert.DoesNotContain(messages, s => s.StartsWith("UNIFORM TAIL: Testing"));
        }
        else if (test == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(i, f.Image, baseline, progress, stop.Token));
        else
        {
            Assert.Equal(success, await service.TryRecoverAsync(i, f.Image, baseline, progress) is not null);
            if (success) { Assert.Equal(1, service.DistinctCrcCandidates); Assert.Equal(1, service.MaterializationsAttempted); }
            if (test is "md5" or "sha1") Assert.Equal(1, service.MaterializationsAttempted);
        }
        Assert.Equal(success ? File.ReadAllBytes(f.Target) : original, File.ReadAllBytes(f.Image));
        if (success) Assert.Contains(messages, s => s.Contains("Version was selected by hashes, not inferred from the logs"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.poweriso-candidate"));
    }

    private sealed class Fixture(int mode) : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dic-scribe-version-" + Guid.NewGuid().ToString("N"));
        public string Image => Path.Combine(Root, "baseline.bin"); public string Target => Path.Combine(Root, "target.bin");
        private string Main => Path.Combine(Root, "disc_mainInfo.txt"); private string Log => Path.Combine(Root, "disc_volDesc.txt");
        public int User => mode == 1 ? 16 : 24;
        public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public async Task Prepare(string version)
        {
            Directory.CreateDirectory(Root); var baseline = new byte[64 * 2352];
            for (int lba = 0; lba < 64; lba++) Build(lba, new byte[2048], baseline.AsSpan(lba * 2352, 2352));
            // Independent, already preserved data elsewhere in the system area.
            var marker = new byte[2048]; "existing system bytes"u8.CopyTo(marker); Build(5, marker, baseline.AsSpan(5 * 2352, 2352));
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "CD-RTOS CD-BRIDGE"u8.CopyTo(pvd.AsSpan(8)); Both(pvd.AsSpan(80), 64); Both(pvd.AsSpan(132), 10);
            pvd[129] = pvd[130] = 8; BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 19); BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), 20);
            DicJolietPrimaryExtentTests.Record(pvd.AsSpan(156), 24, 2048, true, [0]); Build(16, pvd, baseline.AsSpan(16 * 2352, 2352));
            var native = new StringBuilder("========== Check Volume Descriptor ==========\n"); DicJolietPrimaryExtentTests.Dump(native, 16, pvd); File.WriteAllText(Main, native.ToString());
            File.WriteAllText(Log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nSystem Identifier: CD-RTOS CD-BRIDGE\nVolume Space Size: 64\n");
            byte[] target = baseline.ToArray(), banner = new byte[2048];
            Encoding.ASCII.GetBytes("Produced by Meridian Data, Inc. Personal Scribe v" + version + "  copyright 1991-1993").CopyTo(banner, 0);
            Build(15, banner, target.AsSpan(15 * 2352, 2352)); File.WriteAllBytes(Image, baseline); File.WriteAllBytes(Target, target);
            Inspection = await Expected(new(Image, Log, SkeletonImageKind.Raw2352, 2352, 0, 64, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [Main]));
        }
        public async Task<SkeletonInspectionResult> Expected(SkeletonInspectionResult i)
        { var h = await new HashCalculationService().CalculateAsync(Target, new()); return i with { ExpectedImageCrc32 = h.Hashes["CRC32"], ExpectedImageMd5 = h.Hashes["MD5"], ExpectedImageSha1 = h.Hashes["SHA-1"] }; }
        private void Build(int lba, byte[] data, Span<byte> frame)
        { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, data, frame); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, data, 0, 0, 8, 0, frame); }
        public byte[] Frame(int lba) => File.ReadAllBytes(Image).AsSpan(lba * 2352, 2352).ToArray();
        public void Mutate(int lba, Action<byte[]> action, bool parity = true)
        { var bytes = File.ReadAllBytes(Image); var frame = Frame(lba); action(frame); if (parity) SkeletonResurrectionService.RebuildForm1ProtectionFields(frame); frame.CopyTo(bytes, lba * 2352); File.WriteAllBytes(Image, bytes); }
        public void CapturePartial()
        { var frame = Frame(15); CdPregapScrambleService.ScrambleSectorInPlace(frame); int count = User + 64; var shifted = new byte[2352]; frame.AsSpan(0, count).CopyTo(shifted.AsSpan(2352 - count)); var text = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"); DicJolietPrimaryExtentTests.Dump(text, 15, shifted); File.AppendAllText(Main, text.ToString()); }
        private static void Both(Span<byte> output, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(output, n); BinaryPrimitives.WriteUInt32BigEndian(output[4..], n); }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
    private sealed class Inline(Action<string> action) : IProgress<string> { public void Report(string value) => action(value); }
}
