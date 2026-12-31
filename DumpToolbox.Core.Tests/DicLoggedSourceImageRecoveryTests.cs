using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicLoggedSourceImageRecoveryTests
{
    [Theory]
    [InlineData(1, 1, "capture")][InlineData(1, 10, "capture")][InlineData(2, 3, "capture")]
    [InlineData(1, 150, "crop-only")][InlineData(2, 10, "crop-only")]
    [InlineData(1, 10, "donor-scan")][InlineData(2, 10, "donor-scan")]
    [InlineData(1, 10, "crc")][InlineData(1, 10, "md5")][InlineData(2, 10, "sha1")]
    [InlineData(1, 10, "no-strong")][InlineData(1, 10, "unaligned")]
    [InlineData(2, 10, "short")][InlineData(1, 10, "wrong-prefix")]
    [InlineData(1, 10, "changed")][InlineData(2, 10, "cancel")]
    [InlineData(1, 10, "intermediate-capture")][InlineData(2, 10, "intermediate-capture")]
    public async Task LoggedBoundaryAndCapturedErrorsAreVerifiedTogetherBeforeDonorPromotion(int mode, int extra, string scenario)
    {
        using var f = await Fixture.Create(mode == 1 ? Iso2BinModeSelection.Mode1 : Iso2BinModeSelection.Mode2Form1);
        byte[] target = f.TargetBytes.ToArray(), prefix = scenario == "crop-only" ? target.ToArray() : f.SourceBytes.ToArray();
        var paths = f.Inspection.CompanionPaths!.ToList();
        if (scenario != "crop-only")
        {
            byte[] loggedFrame = new byte[2352];
            if (scenario == "intermediate-capture") Array.Fill(loggedFrame, (byte)0x55);
            else target.AsSpan(23 * 2352, 2352).Clear();
            string error = Path.Combine(f.Root, "disc_mainError.txt");
            var text = new StringBuilder("LBA[000023, 0x00017]: Track[01]: Invalid sync. Skip descrambling\n========== LBA[000023, 0x00017]: Main Channel ==========\n");
            for (int at = 0; at < 2352; at += 16) text.AppendLine($"{at:X4} : " + string.Join(' ', loggedFrame.AsSpan(at, 16).ToArray().Select(b => b.ToString("X2"))));
            File.WriteAllText(error, text.ToString()); paths.Add(error);
        }
        File.WriteAllBytes(f.Target, target); var h = await new HashCalculationService().CalculateAsync(f.Target, new());
        byte[] source = new byte[prefix.Length + extra * 2352 + (scenario == "unaligned" ? 1 : 0)];
        prefix.CopyTo(source, 0); source.AsSpan(prefix.Length).Fill(0xa5);
        if (scenario == "short") source = prefix[..^2352];
        if (scenario == "wrong-prefix") source[5 * 2352 + 100] ^= 1;
        File.WriteAllBytes(f.Source, source);
        var i = f.Inspection with { CompanionPaths = paths, ExpectedImageCrc32 = scenario == "crc" ? "00000000" : h.Hashes["CRC32"],
            ExpectedImageMd5 = scenario == "md5" ? new string('0', 32) : h.Hashes["MD5"],
            ExpectedImageSha1 = scenario == "sha1" ? new string('0', 40) : h.Hashes["SHA-1"] };
        if (scenario == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        using var stop = new CancellationTokenSource(); var messages = new List<string>();
        var progress = new Callback(s => { messages.Add(s); if (!s.StartsWith("DIC SOURCE: Testing shared")) return;
            if (scenario == "changed") File.SetLastWriteTimeUtc(f.Source, File.GetLastWriteTimeUtc(f.Source).AddSeconds(3));
            if (scenario == "cancel") stop.Cancel(); });
        bool accept = scenario is "capture" or "crop-only" or "donor-scan" or "intermediate-capture";
        if (scenario == "donor-scan")
        {
            var donor = await new DicDonorImageService().MatchAsync(i, f.Source, f.Cache, false);
            Assert.NotEqual(f.Source, donor.ImagePath); Assert.Equal(target, File.ReadAllBytes(donor.ImagePath)); Assert.True(donor.SameDisc);
        }
        else if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicLoggedSourceImageRecoveryService().TryRecoverAsync(i, f.Source, f.Cache, progress, stop.Token));
        else
        {
            var result = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(i, f.Source, f.Cache, progress, stop.Token);
            Assert.Equal(accept, result is not null);
            if (result is not null) Assert.Equal(target, File.ReadAllBytes(result.FilePath));
        }
        Assert.Equal(source, File.ReadAllBytes(f.Source));
        if (!accept) Assert.True(!Directory.Exists(f.Cache) || Directory.GetFiles(f.Cache).Length == 0);
        if (accept && scenario != "donor-scan") Assert.Contains(messages, s => s.Contains("extra raw sector(s)"));
    }

    private sealed class Callback(Action<string> action) : IProgress<string> { public void Report(string message) => action(message); }

    [Theory]
    [InlineData(1, "verified")][InlineData(2, "verified")]
    [InlineData(1, "no-proof")][InlineData(2, "wrong-sha1")]
    [InlineData(1, "capture-disagrees")][InlineData(2, "metadata-changed")]
    [InlineData(1, "native-override")]
    public async Task FirstRebuildPreservesOnlyLoggedFaultsConfirmedByCompleteRawTarget(int mode, string scenario)
    {
        using var f = await Fixture.Create(mode == 1 ? Iso2BinModeSelection.Mode1 : Iso2BinModeSelection.Mode2Form1);
        byte[] target = f.TargetBytes.ToArray(), header = target.AsSpan(23 * 2352 + 12, 4).ToArray();
        target.AsSpan(23 * 2352, 2352).Clear(); File.WriteAllBytes(f.Target, target);
        var h = await new HashCalculationService().CalculateAsync(f.Target, new());
        string error = Path.Combine(f.Root, "disc_mainError.txt");
        byte[] logged = new byte[2352]; if (scenario == "capture-disagrees") Array.Fill(logged, (byte)0x55);
        var text = new StringBuilder("LBA[000023, 0x00017]: Track[01]: Invalid sync. Skip descrambling\n========== LBA[000023, 0x00017]: Main Channel ==========\n");
        for (int at = 0; at < 2352; at += 16) text.AppendLine($"{at:X4} : " + string.Join(' ', logged.AsSpan(at, 16).ToArray().Select(b => b.ToString("X2"))));
        File.WriteAllText(error, text.ToString());
        string skeleton = Path.Combine(f.Root, "working-skeleton.bin"); File.WriteAllBytes(skeleton, f.TargetBytes);
        var i = f.Inspection with { SkeletonPath = skeleton, Entries = [], CompanionPaths = f.Inspection.CompanionPaths!.Append(error).ToArray(),
            ExpectedImageCrc32 = h.Hashes["CRC32"], ExpectedImageMd5 = h.Hashes["MD5"], ExpectedImageSha1 = scenario == "wrong-sha1" ? new string('0', 40) : h.Hashes["SHA-1"],
            DicRawHeaderOverrides = new Dictionary<long, byte[]> { [23] = header } };
        if (scenario == "native-override") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [23] = Enumerable.Repeat((byte)0x55, 2352).ToArray() } };
        if (scenario != "no-proof") DicVerifiedDonorMetadata.Remember(i, f.Target, h, default);
        if (scenario == "metadata-changed") { var changed = f.TargetBytes.ToArray(); changed[16 * 2352 + (mode == 1 ? 16 : 24) + 100] ^= 1; File.WriteAllBytes(skeleton, changed); }
        string output = Path.Combine(f.Root, "rebuilt.bin"); var messages = new List<string>();
        await new SkeletonResurrectionService().ResurrectAsync(i, new Dictionary<string, SkeletonSourceMatch>(), output, false, activity: new Callback(messages.Add));
        Assert.Equal(scenario == "verified", File.ReadAllBytes(output).AsSpan().SequenceEqual(target));
        if (scenario == "verified") Assert.Contains(messages, m => m.Contains("complete error-log sector capture(s)"));
        if (scenario == "native-override") Assert.All(File.ReadAllBytes(output).Skip(23 * 2352), b => Assert.Equal((byte)0x55, b));
        Assert.Equal(scenario == "native-override" ? 1 : 0, i.DicExactRawSectorOverrides?.Count ?? 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawDonorCombinesPayloadAndExactSectorCaptures(bool wrongSha1)
    {
        using var f = await Fixture.Create(Iso2BinModeSelection.Mode1);
        byte[] target = f.TargetBytes.ToArray();
        target.AsSpan(23 * 2352, 2352).Fill(0x55); // Exact captures may be noncanonical.
        File.WriteAllBytes(f.Target, target);
        var h = await new HashCalculationService().CalculateAsync(f.Target, new());
        var i = f.Inspection with
        {
            ExpectedImageCrc32 = h.Hashes["CRC32"], ExpectedImageMd5 = h.Hashes["MD5"],
            ExpectedImageSha1 = wrongSha1 ? new string('0', 40) : h.Hashes["SHA-1"],
            DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [23] = target.AsSpan(23 * 2352, 2352).ToArray() }
        };
        var recovered = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(i, f.Source, f.Cache);
        Assert.Equal(!wrongSha1, recovered is not null);
        Assert.Equal(f.SourceBytes, File.ReadAllBytes(f.Source));
        if (recovered is not null) Assert.Equal(target, File.ReadAllBytes(recovered.FilePath));
        else Assert.Empty(Directory.GetFiles(f.Cache));
    }

    [Theory]
    [InlineData(Iso2BinModeSelection.Mode1)]
    [InlineData(Iso2BinModeSelection.Mode2Form1)]
    public async Task CapturedPayloadRepairsRawCopyWithoutNormalizingOtherSectors(Iso2BinModeSelection mode)
    {
        using var fixture = await Fixture.Create(mode);
        var result = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(
            fixture.Inspection, fixture.Source, fixture.Cache);
        Assert.NotNull(result);
        Assert.NotEqual(fixture.Source, result.FilePath);
        Assert.Equal(fixture.TargetBytes, File.ReadAllBytes(result.FilePath));
        Assert.Equal(fixture.SourceBytes, File.ReadAllBytes(fixture.Source));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectCrcCannotPromoteCandidateWithWrongStrongHash(bool wrongMd5)
    {
        using var fixture = await Fixture.Create(Iso2BinModeSelection.Mode1);
        var inspection = wrongMd5
            ? fixture.Inspection with { ExpectedImageMd5 = new string('0', 32) }
            : fixture.Inspection with { ExpectedImageSha1 = new string('0', 40) };
        var result = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(
            inspection, fixture.Source, fixture.Cache);
        Assert.Null(result);
        Assert.Equal(fixture.SourceBytes, File.ReadAllBytes(fixture.Source));
        Assert.Empty(Directory.GetFiles(fixture.Cache));
    }

    [Fact]
    public async Task CrcOnlyTargetCannotAuthorizeAReplacementDonor()
    {
        using var fixture = await Fixture.Create(Iso2BinModeSelection.Mode1);
        var inspection = fixture.Inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        Assert.Null(await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(
            inspection, fixture.Source, fixture.Cache));
        Assert.Equal(fixture.SourceBytes, File.ReadAllBytes(fixture.Source));
        Assert.False(Directory.Exists(fixture.Cache));
    }

    [Fact]
    public async Task MatchingCapturesDoNotCreateAnUnnecessaryCopy()
    {
        using var fixture = await Fixture.Create(Iso2BinModeSelection.Mode1);
        var result = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(
            fixture.Inspection, fixture.Target, fixture.Cache);
        Assert.Null(result);
        Assert.False(Directory.Exists(fixture.Cache));
    }

    [Fact]
    public async Task CookedSourceIsNotPromotedToRawEvidenceEvenWhenLengthsCoincide()
    {
        using var fixture = await Fixture.Create(Iso2BinModeSelection.Mode1);
        string cooked = Path.Combine(fixture.Root, "same-length.iso");
        var bytes = new byte[128 * 2352]; // Also a valid length for 147 cooked sectors.
        "CD001"u8.CopyTo(bytes.AsSpan(16 * 2048 + 1));
        bytes[16 * 2048] = 1;
        File.WriteAllBytes(cooked, bytes);
        var hashes = await new HashCalculationService().CalculateAsync(cooked, new());
        var inspection = fixture.Inspection with
        {
            SectorCount = 128, ExpectedImageCrc32 = hashes.Hashes["CRC32"],
            ExpectedImageMd5 = hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"]
        };
        Assert.Null(await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(inspection, cooked, fixture.Cache));
        Assert.Equal(bytes, File.ReadAllBytes(cooked));
        Assert.False(Directory.Exists(fixture.Cache));
    }

    [Fact]
    public async Task DonorScanUsesOnlyTheVerifiedCopyWhenOriginalDescriptorDiffers()
    {
        using var fixture = await Fixture.Create(Iso2BinModeSelection.Mode1);
        var donor = await new DicDonorImageService().MatchAsync(
            fixture.Inspection, fixture.Source, fixture.Cache, applySameDiscMetadata: false);
        Assert.True(donor.PvdMatches);
        Assert.True(donor.SameDisc);
        Assert.NotEqual(fixture.Source, donor.ImagePath);
        Assert.Equal(fixture.TargetBytes, File.ReadAllBytes(donor.ImagePath));
        Assert.Equal(fixture.SourceBytes, File.ReadAllBytes(fixture.Source));
        Assert.Contains(donor.Warnings, w => w.Contains("every supplied target hash"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CookedMode1SourceNeedsCompleteNativeMapAndAllHashes(bool wrongMd5)
    {
        using var fixture = await Fixture.Create(Iso2BinModeSelection.Mode1);
        var target = fixture.TargetBytes.ToArray();
        SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(7 * 2352, 2352));
        File.WriteAllBytes(fixture.Target, target);
        var expected = await new HashCalculationService().CalculateAsync(fixture.Target, new());
        var headers = Enumerable.Range(0, 24).ToDictionary(n => (long)n, n => target.AsSpan(n * 2352 + 12, 4).ToArray());
        var inspection = fixture.Inspection with { ExpectedImageCrc32 = expected.Hashes["CRC32"],
            ExpectedImageMd5 = wrongMd5 ? new string('0', 32) : expected.Hashes["MD5"], ExpectedImageSha1 = expected.Hashes["SHA-1"],
            DicRawHeaderOverrides = headers, DicUnresolvedEccEdcMismatchLbas = new HashSet<long>() };
        string cooked = Path.Combine(fixture.Root, "target.iso");
        var payload = File.ReadAllBytes(cooked);
        "CD-XA001"u8.CopyTo(payload.AsSpan(16 * 2048 + 1024)); // A marker must not override native Mode 1 evidence.
        File.WriteAllBytes(cooked, payload);
        var result = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(inspection, cooked, fixture.Cache);
        Assert.Equal(!wrongMd5, result is not null);
        if (result is not null) Assert.Equal(target, File.ReadAllBytes(result.FilePath));
        else Assert.Empty(Directory.GetFiles(fixture.Cache));
        Assert.Equal(payload, File.ReadAllBytes(cooked));
        var partial = inspection with { DicRawHeaderOverrides = headers.Where(p => p.Key != 10).ToDictionary(p => p.Key, p => p.Value) };
        Assert.Null(await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(partial, cooked, fixture.Cache));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "DicLoggedSource-" + Guid.NewGuid().ToString("N"));
        public string Source => Path.Combine(Root, "source.bin");
        public string Target => Path.Combine(Root, "target.bin");
        public string Cache => Path.Combine(Root, "cache");
        public byte[] TargetBytes { get; private set; } = [];
        public byte[] SourceBytes { get; private set; } = [];
        public SkeletonInspectionResult Inspection { get; private set; } = null!;

        public static async Task<Fixture> Create(Iso2BinModeSelection mode)
        {
            var fixture = new Fixture(); Directory.CreateDirectory(fixture.Root);
            byte[] cooked = CookedImage();
            string iso = Path.Combine(fixture.Root, "target.iso"); File.WriteAllBytes(iso, cooked);
            await new Iso2BinService().ConvertAsync(iso, fixture.Target, mode);
            fixture.TargetBytes = File.ReadAllBytes(fixture.Target);
            fixture.TargetBytes[7 * 2352 + 2200] ^= 0x80; // Unrelated noncanonical protection must survive unchanged.
            File.WriteAllBytes(fixture.Target, fixture.TargetBytes);
            fixture.SourceBytes = (byte[])fixture.TargetBytes.Clone();
            int user = mode == Iso2BinModeSelection.Mode1 ? 16 : 24;
            fixture.SourceBytes.AsSpan(16 * 2352 + user + 1888, 101).Fill(0x11);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(fixture.SourceBytes.AsSpan(16 * 2352, 2352));
            File.WriteAllBytes(fixture.Source, fixture.SourceBytes);
            string log = Path.Combine(fixture.Root, "disc_mainInfo.txt");
            var text = new StringBuilder("========== LBA[000016, 0x00010]: Main Channel ==========\n");
            for (int offset = 0; offset < 2048; offset += 16)
                text.Append(offset.ToString("X4")).Append(" : ")
                    .Append(string.Join(' ', cooked.AsSpan(16 * 2048 + offset, 16).ToArray().Select(b => b.ToString("X2"))))
                    .AppendLine("   .");
            File.WriteAllText(log, text.ToString());
            var hashes = await new HashCalculationService().CalculateAsync(fixture.Target, new());
            fixture.Inspection = new(fixture.Target, log, SkeletonImageKind.Raw2352, 2352, 0, 24,
                [], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], hashes.Hashes["MD5"], hashes.Hashes["SHA-1"], [log]);
            return fixture;
        }

        private static byte[] CookedImage()
        {
            var cooked = new byte[24 * 2048];
            var pvd = cooked.AsSpan(16 * 2048, 2048);
            pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
            pvd.Slice(40, 32).Fill((byte)' ');
            Both(pvd[80..], 24);
            BinaryPrimitives.WriteUInt16LittleEndian(pvd[128..], 2048);
            BinaryPrimitives.WriteUInt16BigEndian(pvd[130..], 2048);
            Record(pvd[156..], 0);
            new Random(41).NextBytes(pvd.Slice(1888, 101));
            cooked[17 * 2048] = 255; "CD001"u8.CopyTo(cooked.AsSpan(17 * 2048 + 1)); cooked[17 * 2048 + 6] = 1;
            Record(cooked.AsSpan(20 * 2048), 0); Record(cooked.AsSpan(20 * 2048 + 34), 1);
            return cooked;
        }

        private static void Both(Span<byte> data, uint value)
        { BinaryPrimitives.WriteUInt32LittleEndian(data, value); BinaryPrimitives.WriteUInt32BigEndian(data[4..], value); }
        private static void Record(Span<byte> data, byte id)
        {
            data[0] = 34; Both(data[2..], 20); Both(data[10..], 2048); data[25] = 2;
            data[28] = 1; data[31] = 1; data[32] = 1; data[33] = id;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
