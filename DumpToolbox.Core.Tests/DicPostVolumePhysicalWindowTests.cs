using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicPostVolumePhysicalWindowTests
{
    [Theory]
    [InlineData("direct")][InlineData("shared")][InlineData("blank-writer")]
    [InlineData("crc")][InlineData("md5")][InlineData("sha1")][InlineData("partial")]
    [InlineData("mode2")][InlineData("tail150")][InlineData("tail152")]
    [InlineData("tail-payload")][InlineData("tail-header")][InlineData("tail-ecc")]
    [InlineData("tail-live")][InlineData("tail-recipe")][InlineData("outside-window")]
    public async Task Mode1BoundaryReplayRequiresOneBlockAnd150CanonicalEmptySectors(string fault)
    {
        using var f = new Fixture(fault == "mode2" ? 2 : 1, fault == "outside-window" ? 207 : 307, false,
            tailLength: fault == "tail150" ? 150 : fault == "tail152" ? 152 : 151);
        await f.Prepare(); var i = f.Inspection;
        if (fault == "blank-writer") f.ChangePvd(p => p.AsSpan(8, 32).Clear());
        if (fault == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "partial") f.CapturePartial();
        const int tail = Fixture.Volume + 149;
        if (fault is "tail-payload" or "tail-header" or "tail-ecc")
        {
            byte[] bytes = File.ReadAllBytes(f.Image); var frame = bytes.AsSpan(tail * 2352, 2352).ToArray();
            if (fault == "tail-payload") { frame[16] = 1; SkeletonResurrectionService.RebuildForm1ProtectionFields(frame); }
            else frame[fault == "tail-header" ? 12 : 2248] ^= 1;
            frame.CopyTo(bytes, tail * 2352);
            File.WriteAllBytes(f.Image, bytes);
        }
        if (fault == "tail-live") i = i with { Entries = i.Entries.Append(new("/live", tail, 1, null, null)).ToArray() };
        if (fault == "tail-recipe") i = i with { DicExactZeroSectorLbas = new HashSet<long> { tail } };
        byte[] original = File.ReadAllBytes(f.Image); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var service = new DicPostVolumeReplayRecoveryService(); bool success = fault is "direct" or "shared";
        // Blank writer changes the captured descriptor too. Recompute the independent
        // target with that descriptor; it must not be selected from a title/build name.
        if (fault == "blank-writer")
        {
            byte[] expected = File.ReadAllBytes(f.Target); original.AsSpan(16 * 2352, 2352).CopyTo(expected.AsSpan(16 * 2352));
            File.WriteAllBytes(f.Target, expected); var hashes = await new HashCalculationService().CalculateAsync(f.Target, new());
            i = i with { ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"] }; success = true;
        }
        bool actual = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, f.Matches.Count, 0, baseline.FileLength), f.Matches, f.Sources,
                new(false, 0, 0, 0, "no Joliet", []), false, baseline) == true
            : await service.TryRecoverPhysicalWindowAsync(i, f.Image, f.Matches, f.Sources, baseline) is not null;
        Assert.Equal(success, actual);
        Assert.Equal(success ? File.ReadAllBytes(f.Target) : original, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.poweriso-candidate"));
    }

    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "shared")][InlineData(2, "shared")][InlineData(2, "old-misses")]
    [InlineData(1, "boundary")][InlineData(2, "outside-window")][InlineData(2, "duplicates")]
    [InlineData(1, "crc")][InlineData(2, "md5")][InlineData(1, "sha1")]
    [InlineData(1, "md5-only")][InlineData(2, "sha1-only")][InlineData(1, "no-strong")][InlineData(2, "bad-hash")]
    [InlineData(1, "size")][InlineData(2, "source-kind")][InlineData(1, "base")]
    [InlineData(1, "writer")][InlineData(2, "endian")][InlineData(1, "no-native")]
    [InlineData(1, "capture")][InlineData(2, "partial")][InlineData(1, "raw-override")][InlineData(2, "zero")]
    [InlineData(1, "fill")][InlineData(2, "qfault")][InlineData(1, "no-edc")][InlineData(2, "block")]
    [InlineData(1, "reserved")][InlineData(2, "ecc")][InlineData(1, "header")][InlineData(2, "xa")]
    [InlineData(1, "nonzero")][InlineData(2, "live-dest")][InlineData(1, "shared-owner")]
    [InlineData(1, "source-bytes")][InlineData(2, "source-length")][InlineData(1, "source-outside")]
    [InlineData(1, "generated")][InlineData(2, "image-source")][InlineData(1, "missing")]
    [InlineData(1, "form2")][InlineData(2, "physical-count")][InlineData(1, "cancel")]
    public async Task PhysicalSourceWindowRemovesFileCountBiasAndRequiresEveryGuard(int mode, string fault)
    {
        using var f = new Fixture(mode, fault == "boundary" ? 208 : fault == "outside-window" ? 207 : 307, fault == "duplicates");
        await f.Prepare(); var i = f.Inspection; var matches = new Dictionary<string, SkeletonSourceMatch>(f.Matches);
        if (fault == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "md5-only") i = i with { ExpectedImageSha1 = null };
        if (fault == "sha1-only") i = i with { ExpectedImageMd5 = null };
        if (fault == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "bad-hash") i = i with { ExpectedImageMd5 = "not-md5" };
        if (fault == "size") i = i with { SectorCount = i.SectorCount + 1 };
        if (fault == "source-kind") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        if (fault == "base") i = i with { BaseLba = 1 };
        if (fault == "writer") f.ChangePvd(p => p[8] = (byte)'X');
        if (fault == "endian") f.ChangePvd(p => p[84] ^= 1);
        if (fault == "no-native") i = i with { CompanionPaths = [] };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { Fixture.Volume } };
        if (fault == "partial") f.CapturePartial();
        if (fault == "raw-override") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [Fixture.Volume] = f.Destination() } };
        if (fault == "zero") i = i with { DicExactZeroSectorLbas = new HashSet<long> { Fixture.Volume } };
        if (fault == "fill") i = i with { DicLoggedFill55ExceptHeaderLbas = new HashSet<long> { Fixture.Volume } };
        if (fault == "qfault") i = i with { DicMode2Form1QFaultLbas = new HashSet<long> { Fixture.Volume } };
        if (fault == "no-edc") i = i with { NoEdcLbas = new HashSet<long> { Fixture.Volume } };
        if (fault == "block") i = i with { DicBlockIndicatorLbas = new HashSet<long> { Fixture.Volume } };
        if (fault == "reserved") i = i with { DicMode1ReservedOverrides = new Dictionary<long, byte[]> { [Fixture.Volume] = new byte[8] } };
        if (fault == "ecc") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { Fixture.Volume } };
        if (fault == "header") f.ChangeDestination(b => b[12] ^= 1);
        if (fault == "xa") f.ChangeDestination(b => b[16] ^= 1);
        if (fault == "nonzero") f.ChangeDestination(b => { b[mode == 1 ? 16 : 24] = 1; SkeletonResurrectionService.RebuildForm1ProtectionFields(b); });
        if (fault == "live-dest") i = i with { Entries = i.Entries.Append(new("/live", Fixture.Volume, 1, null, null)).ToArray() };
        if (fault == "shared-owner") i = i with { Entries = i.Entries.Append(f.Entry with { Path = "/other" }).ToArray() };
        var m = matches[f.Entry.Path];
        if (fault == "source-bytes") { using var file = File.OpenWrite(m.SourcePath); file.Position = f.SourceOffset; file.WriteByte(0); }
        if (fault == "source-length") { using var file = File.OpenWrite(m.SourcePath); file.SetLength(file.Length - 1); }
        if (fault == "source-outside") { string outside = Path.Combine(f.Root, "outside.bin"); File.Copy(m.SourcePath, outside); matches[f.Entry.Path] = m with { SourcePath = outside }; }
        if (fault == "generated") matches[f.Entry.Path] = m with { GeneratedPayload = [1] };
        if (fault == "image-source") matches[f.Entry.Path] = m with { SourceImageLba = 0 };
        if (fault == "missing") matches.Remove(f.Entry.Path);
        if (fault is "form2" or "physical-count") i = i with { Entries = i.Entries.Select(e => e.Path == f.Entry.Path ? fault == "form2" ? e with { ContainsMode2Form2 = true } : e with { PhysicalSectorCount = 1 } : e).ToArray() };
        byte[] original = File.ReadAllBytes(f.Image); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var service = new DicPostVolumeReplayRecoveryService(); var messages = new List<string>(); using var cancel = new CancellationTokenSource();
        var progress = new Inline(s => { messages.Add(s); if (fault == "cancel" && s.StartsWith("POST-VOLUME WINDOW:")) cancel.Cancel(); });
        bool success = fault is "direct" or "shared" or "old-misses" or "boundary" or "duplicates" or "md5-only" or "sha1-only";
        if (fault == "old-misses") Assert.Null(await service.TryRecoverAsync(i, f.Image, baseline));
        if (fault == "shared")
        {
            bool? result = await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, matches.Count, 0, baseline.FileLength), matches, f.Sources,
                new(false, 0, 0, 0, "no Joliet", []), false, baseline, progress);
            Assert.True(result, string.Join(" | ", messages)); Assert.DoesNotContain(messages, s => s.StartsWith("UNIFORM TAIL: Testing"));
        }
        else if (fault == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverPhysicalWindowAsync(i, f.Image, matches, f.Sources, baseline, progress, cancel.Token));
        else
        {
            Assert.Equal(success, await service.TryRecoverPhysicalWindowAsync(i, f.Image, matches, f.Sources, baseline, progress) is not null);
            if (success) { Assert.Equal(1, service.PhysicalWindowDistinctCrcCandidates); Assert.Equal(1, service.PhysicalWindowMaterializations); Assert.InRange(service.PhysicalWindowScreens, 1, 512); }
            if (fault is "md5" or "sha1") Assert.Equal(1, service.PhysicalWindowMaterializations);
        }
        Assert.Equal(success ? File.ReadAllBytes(f.Target) : original, File.ReadAllBytes(f.Image));
        if (success) Assert.Contains(messages, s => s.Contains("Source position was selected by hashes"));
        Assert.Empty(Directory.GetFiles(f.Root, "*.poweriso-candidate"));
        using var checkReleased = File.OpenWrite(m.SourcePath); // CRC-survivor handles must also close after failure/cancellation.
    }

    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")][InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "md5")][InlineData(2, "sha1")][InlineData(1, "crc")]
    [InlineData(2, "capture")][InlineData(1, "raw-override")][InlineData(2, "zero")]
    [InlineData(1, "no-edc")][InlineData(2, "qfault")][InlineData(1, "header")]
    [InlineData(2, "source-bytes")][InlineData(1, "source-end")][InlineData(2, "source-overlap")]
    [InlineData(1, "live-dest")][InlineData(2, "noncontiguous")][InlineData(1, "cancel")]
    public async Task TwoBlockReplayRequiresOneCompleteContiguousOrdinaryRunAndBothSafeDestinations(int mode, string fault)
    {
        // This source is 590 sectors earlier: outside the single-block budget.
        // Both output blocks are nonzero, so a single-block repair cannot match.
        using var f = new Fixture(mode, 130, false, paired: true, noncontiguous: fault == "noncontiguous"); await f.Prepare();
        var i = f.Inspection; var matches = new Dictionary<string, SkeletonSourceMatch>(f.Matches); var m = matches[f.Entry.Path];
        const long second = Fixture.Volume + 1;
        if (fault == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { second } };
        if (fault == "raw-override") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [second] = File.ReadAllBytes(f.Image).AsSpan((int)second * 2352, 2352).ToArray() } };
        if (fault == "zero") i = i with { DicExactZeroSectorLbas = new HashSet<long> { second } };
        if (fault == "no-edc") i = i with { NoEdcLbas = new HashSet<long> { second } };
        if (fault == "qfault") i = i with { DicMode2Form1QFaultLbas = new HashSet<long> { second } };
        if (fault == "header") { var bytes = File.ReadAllBytes(f.Image); bytes[second * 2352 + 12] ^= 1; File.WriteAllBytes(f.Image, bytes); }
        if (fault == "source-bytes") { using var source = File.OpenWrite(m.SourcePath); source.Position = f.SourceOffset + 2048; source.WriteByte(0); }
        if (fault == "source-end")
        {
            long length = f.SourceOffset + 2048; using (var source = File.OpenWrite(m.SourcePath)) source.SetLength(length);
            var shorter = f.Entry with { DataLength = length };
            i = i with { Entries = i.Entries.Select(e => e.Path == shorter.Path ? shorter : e).ToArray() }; matches[shorter.Path] = m with { Entry = shorter };
        }
        if (fault == "source-overlap") i = i with { Entries = i.Entries.Append(new("/overlap", 131, 1, null, null)).ToArray() };
        if (fault == "live-dest") i = i with { Entries = i.Entries.Append(new("/live", (uint)second, 1, null, null)).ToArray() };
        byte[] original = File.ReadAllBytes(f.Image); var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        var service = new DicPostVolumeReplayRecoveryService(); var messages = new List<string>(); using var stop = new CancellationTokenSource();
        var progress = new Inline(s => { messages.Add(s); if (fault == "cancel" && s.StartsWith("POST-VOLUME WINDOW:")) stop.Cancel(); });
        bool success = fault is "direct" or "shared";
        if (fault == "shared") Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 5, 0, baseline.FileLength), matches, f.Sources, new(false, 0, 0, 0, "no Joliet", []), false, baseline, progress));
        else if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverPhysicalWindowAsync(i, f.Image, matches, f.Sources, baseline, progress, stop.Token));
        else
        {
            Assert.Equal(success, await service.TryRecoverPhysicalWindowAsync(i, f.Image, matches, f.Sources, baseline, progress) is not null);
            if (success) { Assert.Equal(1, service.PhysicalWindowDistinctCrcCandidates); Assert.Equal(1, service.PhysicalWindowMaterializations); Assert.InRange(service.PhysicalWindowScreens, 1, 1535); }
        }
        Assert.Equal(success ? File.ReadAllBytes(f.Target) : original, File.ReadAllBytes(f.Image));
        if (success) { Assert.Contains(messages, s => s.Contains("Restored 2 contiguous")); Assert.DoesNotContain(messages, s => s.StartsWith("UNIFORM TAIL: Testing")); }
        using var released = File.OpenWrite(m.SourcePath);
    }

    private sealed class Fixture(int mode, int selected, bool duplicate, bool paired = false, bool noncontiguous = false, int tailLength = 2) : IDisposable
    {
        public const int Volume = 720; private int Count => Volume + tailLength;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dic-postvolume-window-" + Guid.NewGuid().ToString("N"));
        public string Sources => Path.Combine(Root, "files"); public string Image => Path.Combine(Root, "baseline.bin"); public string Target => Path.Combine(Root, "target.bin");
        private string Main => Path.Combine(Root, "disc_mainInfo.txt"); private string Log => Path.Combine(Root, "disc_volDesc.txt");
        private static readonly ConcurrentDictionary<(int Mode, int Tail), byte[]> Blank = new(); private byte[] pvd = null!;
        public long SourceOffset => (selected - Entry.ExtentLba) * 2048;
        public SkeletonContentEntry Entry { get; } = new("/EARLIER.BIN", (uint)(selected - 7), 32 * 2048, null, null);
        public Dictionary<string, SkeletonSourceMatch> Matches { get; } = new(); public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public async Task Prepare()
        {
            Directory.CreateDirectory(Sources); byte[] baseline = Blank.GetOrAdd((mode, tailLength), _ => { var b = new byte[Count * 2352]; for (int n = 0; n < Count; n++) Build(n, new byte[2048], b.AsSpan(n * 2352, 2352)); return b; }).ToArray();
            pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1; "CD-RTOS CD-BRIDGE"u8.CopyTo(pvd.AsSpan(8)); Both(pvd.AsSpan(80), Volume); Both(pvd.AsSpan(132), 10); pvd[129] = pvd[130] = 8;
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 19); BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), 20); DicJolietPrimaryExtentTests.Record(pvd.AsSpan(156), 24, 2048, true, [0]); Build(16, pvd, baseline.AsSpan(16 * 2352, 2352));
            byte[] source = new byte[Entry.DataLength]; new Random(81).NextBytes(source); source[SourceOffset] = 97;
            if (duplicate) source.AsSpan((int)SourceOffset, 2048).CopyTo(source.AsSpan((int)SourceOffset + 2048));
            void Add(SkeletonContentEntry entry, byte[] data, string name)
            { string path = Path.Combine(Sources, name); File.WriteAllBytes(path, data); Matches[entry.Path] = new(entry, path, "", false, "ISO9660 exact relative path+filename+size", name); for (int n = 0; n < data.Length / 2048; n++) Build((int)entry.ExtentLba + n, data.AsSpan(n * 2048, 2048).ToArray(), baseline.AsSpan(((int)entry.ExtentLba + n) * 2352, 2352)); }
            Add(Entry, source, "Earlier.bin");
            for (int n = 0; n < 4; n++) { var data = new byte[2048]; data[0] = (byte)(n + 1); Add(new("/LATER" + n + ".BIN", (uint)(708 + n), 2048, null, null), data, "Later" + n + ".bin"); }
            var expected = baseline.ToArray(); Build(Volume, source.AsSpan((int)SourceOffset, 2048).ToArray(), expected.AsSpan(Volume * 2352, 2352));
            if (paired) Build(Volume + 1, source.AsSpan((int)SourceOffset + (noncontiguous ? 4096 : 2048), 2048).ToArray(), expected.AsSpan((Volume + 1) * 2352, 2352));
            File.WriteAllBytes(Image, baseline); File.WriteAllBytes(Target, expected); WriteLogs();
            var h = await new HashCalculationService().CalculateAsync(Target, new()); Inspection = new(Image, Log, SkeletonImageKind.Raw2352, 2352, 0, Count, Matches.Values.Select(m => m.Entry).ToArray(), "", 5, 0, SkeletonSourceKind.DiscImageCreator, h.Hashes["CRC32"], h.Hashes["MD5"], h.Hashes["SHA-1"], CompanionPaths: [Main]);
        }
        private void Build(int lba, byte[] data, Span<byte> frame) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, data, frame); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, data, 0, 0, 8, 0, frame); }
        private void WriteLogs() { var text = new StringBuilder("========== Check Volume Descriptor ==========\n"); DicJolietPrimaryExtentTests.Dump(text, 16, pvd); File.WriteAllText(Main, text.ToString()); File.WriteAllText(Log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nSystem Identifier: CD-RTOS CD-BRIDGE\nVolume Space Size: 720\n"); }
        public void ChangePvd(Action<byte[]> action) { action(pvd); byte[] b = File.ReadAllBytes(Image); Build(16, pvd, b.AsSpan(16 * 2352, 2352)); File.WriteAllBytes(Image, b); WriteLogs(); }
        public byte[] Destination() => File.ReadAllBytes(Image).AsSpan(Volume * 2352, 2352).ToArray();
        public void ChangeDestination(Action<byte[]> action) { byte[] b = File.ReadAllBytes(Image), frame = Destination(); action(frame); frame.CopyTo(b, Volume * 2352); File.WriteAllBytes(Image, b); }
        public void CapturePartial() { var frame = Destination(); CdPregapScrambleService.ScrambleSectorInPlace(frame); int n = (mode == 1 ? 16 : 24) + 64; var shifted = new byte[2352]; frame.AsSpan(0, n).CopyTo(shifted.AsSpan(2352 - n)); var text = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"); DicJolietPrimaryExtentTests.Dump(text, Volume, shifted); File.AppendAllText(Main, text.ToString()); }
        private static void Both(Span<byte> bytes, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, n); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], n); }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
    private sealed class Inline(Action<string> action) : IProgress<string> { public void Report(string value) => action(value); }
}
