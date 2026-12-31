using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicPrimoEofGapTests
{
    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "md5-only")][InlineData(2, "sha1-only")]
    [InlineData(1, "full-block")][InlineData(2, "duplicates")]
    [InlineData(1, "crc")][InlineData(2, "md5")][InlineData(1, "sha1")]
    [InlineData(1, "no-strong")][InlineData(2, "bad-hash")]
    [InlineData(1, "size")][InlineData(2, "geometry")]
    [InlineData(1, "writer")][InlineData(2, "version")]
    [InlineData(1, "no-native")][InlineData(2, "endian")]
    [InlineData(1, "capture")][InlineData(2, "partial")]
    [InlineData(1, "raw-override")][InlineData(2, "zero")]
    [InlineData(1, "fill")][InlineData(2, "qfault")]
    [InlineData(1, "edc")][InlineData(2, "block")]
    [InlineData(1, "reserved")][InlineData(2, "ecc")]
    [InlineData(1, "source-bytes")][InlineData(2, "source-size")]
    [InlineData(1, "outside")][InlineData(2, "image-backed")]
    [InlineData(1, "shared-owner")][InlineData(2, "generated")]
    [InlineData(1, "missing")][InlineData(2, "form2")]
    [InlineData(1, "header")][InlineData(2, "xa-copy")]
    [InlineData(1, "nonzero")][InlineData(2, "physical-count")]
    [InlineData(1, "cancel")][InlineData(2, "source-kind")]
    public async Task OneBoundedPrefixFallbackRequiresSourceLogGeometryAndEveryHash(int mode, string fault)
    {
        using var f = new Fixture(mode, fault == "full-block" ? 2048 : fault == "duplicates" ? 100 : 37, fault == "duplicates");
        await f.Prepare(); var i = f.Inspection; var matches = new Dictionary<string, SkeletonSourceMatch>(f.Matches);
        if (fault == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "md5-only") i = i with { ExpectedImageSha1 = null };
        if (fault == "sha1-only") i = i with { ExpectedImageMd5 = null };
        if (fault == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "bad-hash") i = i with { ExpectedImageSha1 = "not a SHA1" };
        if (fault == "size") i = i with { SectorCount = i.SectorCount + 1 };
        if (fault == "geometry") f.ChangeVolume(false);
        if (fault == "endian") f.ChangeVolume(true);
        if (fault is "writer" or "version") f.ChangeWriter(fault == "writer" ? "OTHER 1.1.338" : "PRIMOSDK 1.1.339");
        if (fault == "no-native") i = i with { CompanionPaths = [] };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { Fixture.Gap } };
        if (fault == "partial") f.CapturePartial();
        if (fault == "raw-override") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [Fixture.Gap] = f.GapFrame() } };
        if (fault == "zero") i = i with { DicExactZeroSectorLbas = new HashSet<long> { Fixture.Gap } };
        if (fault == "fill") i = i with { DicLoggedFill55ExceptHeaderLbas = new HashSet<long> { Fixture.Gap } };
        if (fault == "qfault") i = i with { DicMode2Form1QFaultLbas = new HashSet<long> { Fixture.Gap } };
        if (fault == "edc") i = i with { NoEdcLbas = new HashSet<long> { Fixture.Gap } };
        if (fault == "block") i = i with { DicBlockIndicatorLbas = new HashSet<long> { Fixture.Gap } };
        if (fault == "reserved") i = i with { DicMode1ReservedOverrides = new Dictionary<long, byte[]> { [Fixture.Gap] = new byte[8] } };
        if (fault == "ecc") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { Fixture.Gap } };
        var m = matches[f.Entry.Path];
        if (fault == "source-bytes") { using var b = File.OpenWrite(m.SourcePath); b.Position = Fixture.SourceOffset; b.WriteByte(0); }
        if (fault == "source-size") { using var b = File.OpenWrite(m.SourcePath); b.SetLength(b.Length - 1); }
        if (fault == "outside") { string copy = Path.Combine(f.Root, "outside.bin"); File.Copy(m.SourcePath, copy); matches[f.Entry.Path] = m with { SourcePath = copy }; }
        if (fault == "image-backed") matches[f.Entry.Path] = m with { SourceImageLba = 0 };
        if (fault == "generated") matches[f.Entry.Path] = m with { GeneratedPayload = [1] };
        if (fault == "missing") matches.Clear();
        if (fault == "shared-owner") i = i with { Entries = [f.Entry, f.Entry with { Path = "/OTHER.BIN" }] };
        if (fault == "form2") i = i with { Entries = [f.Entry with { ContainsMode2Form2 = true }] };
        if (fault == "physical-count") i = i with { Entries = [f.Entry with { PhysicalSectorCount = 1 }] };
        if (fault == "header") f.ChangeGap(b => b[12] ^= 1);
        if (fault == "xa-copy") f.ChangeGap(b => b[16] ^= 1);
        if (fault == "nonzero") f.ChangeGap(b => { b[mode == 1 ? 16 : 24] = 1; SkeletonResurrectionService.RebuildForm1ProtectionFields(b); });
        if (fault == "source-kind") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        byte[] original = File.ReadAllBytes(f.Image); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var messages = new List<string>(); var service = new DicPrimoEofGapRecoveryService();
        bool success = fault is "direct" or "shared" or "md5-only" or "sha1-only" or "full-block" or "duplicates";
        if (fault == "shared")
        {
            bool? result = await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 1, 0, baseline.FileLength), matches,
                f.Sources, new(false, 0, 0, 0, "no Joliet needed", []), false, baseline, new Inline(messages.Add), referenceVerifiedIsoMetadataMatches: true);
            Assert.True(result, string.Join(" | ", messages));
            Assert.DoesNotContain(messages, s => s.StartsWith("UNIFORM TAIL: Testing", StringComparison.Ordinal));
        }
        else
        {
            using var cancel = new CancellationTokenSource();
            var progress = new Inline(s => { messages.Add(s); if (fault == "cancel" && s.Contains("CRC screens")) cancel.Cancel(); });
            if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(i, f.Image, matches, f.Sources, baseline, progress, cancel.Token));
            else Assert.True(success == (await service.TryRecoverAsync(i, f.Image, matches, f.Sources, baseline, progress) is not null), string.Join(" | ", messages));
            if (success) { Assert.Equal(1, service.DistinctCrcCandidates); Assert.Equal(1, service.MaterializationsAttempted); }
            if (fault is "md5" or "sha1") Assert.Equal(1, service.MaterializationsAttempted);
        }
        Assert.Equal(success ? File.ReadAllBytes(f.Target) : original, File.ReadAllBytes(f.Image));
        if (success) Assert.Contains(messages, s => s.Contains("Prefix length was selected by hashes"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.poweriso-candidate"));
    }

    private sealed class Fixture(int mode, int prefix, bool duplicatePrefixes) : IDisposable
    {
        public const int Gap = 4200, SourceLba = Gap - 4096, SourceOffset = (SourceLba - 100) * 2048, Count = Gap + 256 + 152;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dic-primo-gap-" + Guid.NewGuid().ToString("N"));
        public string Sources => Path.Combine(Root, "files"); public string Image => Path.Combine(Root, "baseline.bin"); public string Target => Path.Combine(Root, "target.bin");
        private string Main => Path.Combine(Root, "disc_mainInfo.txt"); private string Log => Path.Combine(Root, "disc_volDesc.txt");
        public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public SkeletonContentEntry Entry { get; } = new("/DATA.BIN", 100, (Gap - 100 - 1L) * 2048 + 1377, null, null, RequiresSource: true);
        public Dictionary<string, SkeletonSourceMatch> Matches { get; } = [];
        private readonly Dictionary<int, byte[]> pages = [];
        private static readonly ConcurrentDictionary<int, byte[]> Blank = new();
        private void Frame(int lba, byte[] payload, Span<byte> output) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payload, output); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, output); }
        public async Task Prepare()
        {
            Directory.CreateDirectory(Sources); var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Both(pvd.AsSpan(80), Gap + 256); Both(pvd.AsSpan(132), 10); pvd[129] = pvd[130] = 8; BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 19); BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), 20);
            DicJolietPrimaryExtentTests.Record(pvd.AsSpan(156), 24, 2048, true, [0]); "PRIMOSDK 1.1.338"u8.CopyTo(pvd.AsSpan(574)); pages[16] = pvd;
            pages[19] = new byte[2048]; pages[19][0] = pages[19][6] = 1; BinaryPrimitives.WriteUInt32LittleEndian(pages[19].AsSpan(2), 24);
            pages[20] = new byte[2048]; pages[20][0] = pages[20][7] = 1; BinaryPrimitives.WriteUInt32BigEndian(pages[20].AsSpan(2), 24);
            pages[24] = new byte[2048]; int at = DicJolietPrimaryExtentTests.Record(pages[24], 24, 2048, true, [0]); at += DicJolietPrimaryExtentTests.Record(pages[24].AsSpan(at), 24, 2048, true, [1]); DicJolietPrimaryExtentTests.Record(pages[24].AsSpan(at), 100, (uint)Entry.DataLength, false, "DATA.BIN;1"u8.ToArray());
            byte[] bytes = Enumerable.Range(0, 2048).Select(n => (byte)(n % 251 + 1)).ToArray(); if (duplicatePrefixes) Array.Clear(bytes, prefix, bytes.Length - prefix);
            byte[] source = new byte[Entry.DataLength]; bytes.CopyTo(source, SourceOffset); string file = Path.Combine(Sources, "Data.bin"); File.WriteAllBytes(file, source);
            var blank = Blank.GetOrAdd(mode, _ => { var all = new byte[Count * 2352]; var zero = new byte[2048]; for (int n = 0; n < Count; n++) Frame(n, zero, all.AsSpan(n * 2352, 2352)); return all; });
            byte[] baseline = blank.ToArray(); foreach (var p in pages) Frame(p.Key, p.Value, baseline.AsSpan(p.Key * 2352, 2352)); Frame(SourceLba, bytes, baseline.AsSpan(SourceLba * 2352, 2352));
            byte[] target = baseline.ToArray(), tail = new byte[2048]; bytes.AsSpan(0, prefix).CopyTo(tail); Frame(Gap, tail, target.AsSpan(Gap * 2352, 2352)); File.WriteAllBytes(Image, baseline); File.WriteAllBytes(Target, target); WriteLogs();
            Matches[Entry.Path] = new(Entry, file, "", false, "ISO9660 exact relative path+filename+size", "Data.bin"); var h = await new HashCalculationService().CalculateAsync(Target, new());
            Inspection = new(Image, Log, SkeletonImageKind.Raw2352, 2352, 0, Count, [Entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator, h.Hashes["CRC32"], h.Hashes["MD5"], h.Hashes["SHA-1"], CompanionPaths: [Main]);
        }
        private void WriteLogs() { var s = new StringBuilder("========== Check Volume Descriptor ==========\n"); foreach (var p in pages) DicJolietPrimaryExtentTests.Dump(s, p.Key, p.Value); File.WriteAllText(Main, s.ToString()); File.WriteAllText(Log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 4456\nPath Table Size: 10\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 24\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n"); }
        public void ChangeWriter(string writer) { Array.Clear(pages[16], 574, 128); Encoding.ASCII.GetBytes(writer).CopyTo(pages[16], 574); ChangePvd(); }
        public void ChangeVolume(bool endian) { if (endian) pages[16][84] ^= 1; else Both(pages[16].AsSpan(80), Gap + 257); ChangePvd(); }
        private void ChangePvd() { byte[] b = File.ReadAllBytes(Image); Frame(16, pages[16], b.AsSpan(16 * 2352, 2352)); File.WriteAllBytes(Image, b); WriteLogs(); }
        public byte[] GapFrame() => File.ReadAllBytes(Image).AsSpan(Gap * 2352, 2352).ToArray();
        public void ChangeGap(Action<byte[]> change) { byte[] b = File.ReadAllBytes(Image), frame = b.AsSpan(Gap * 2352, 2352).ToArray(); change(frame); frame.CopyTo(b, Gap * 2352); File.WriteAllBytes(Image, b); }
        public void CapturePartial() { byte[] frame = GapFrame(); CdPregapScrambleService.ScrambleSectorInPlace(frame); int n = (mode == 1 ? 16 : 24) + 64; var shifted = new byte[2352]; frame.AsSpan(0, n).CopyTo(shifted.AsSpan(2352 - n)); var s = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"); DicJolietPrimaryExtentTests.Dump(s, Gap, shifted); File.AppendAllText(Main, s.ToString()); }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
        private static void Both(Span<byte> b, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(b, value); BinaryPrimitives.WriteUInt32BigEndian(b[4..], value); }
    }
    private sealed class Inline(Action<string> report) : IProgress<string> { public void Report(string text) => report(text); }
}
