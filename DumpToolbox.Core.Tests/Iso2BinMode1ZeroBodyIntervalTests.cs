using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinMode1ZeroBodyIntervalTests
{
    [Theory]
    [InlineData(72, 211)]
    [InlineData(32, 9)]
    [InlineData(535, 9)]
    public async Task PublicConversionFindsInteriorIntervalAndEitherRunBoundary(int start, int count)
    {
        using var fixture = new Fixture();
        byte[] expected = Cleared(fixture.Baseline, start, count);
        var result = await new Iso2BinService().ConvertAsync(fixture.Input, fixture.Output,
            Iso2BinModeSelection.Mode1, target: Target(expected));
        Assert.Equal(expected, File.ReadAllBytes(fixture.Output));
        Assert.Equal(fixture.Cooked, File.ReadAllBytes(fixture.Input));
        Assert.Equal((long)expected.Length, result.OutputBytes);
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.partial*"));
    }

    [Theory]
    [InlineData("MD5")]
    [InlineData("SHA1")]
    public async Task WrongStrongHashRejectsCrcHitWithoutWritingCandidate(string wrong)
    {
        using var fixture = new Fixture(); var target = Target(Cleared(fixture.Baseline, 72, 211));
        target = wrong == "MD5" ? target with { Md5 = new string('0', 32) } : target with { Sha1 = new string('0', 40) };
        var logs = new List<string>();
        await new Iso2BinService().ConvertAsync(fixture.Input, fixture.Output, Iso2BinModeSelection.Mode1,
            target: target, activity: new Capture(logs));
        Assert.Equal(fixture.Baseline, File.ReadAllBytes(fixture.Output));
        Assert.Contains(logs, line => line.Contains("rejected by virtual full-image hashes"));
        Assert.DoesNotContain(logs, line => line.StartsWith("Mode 1 CRC candidate:") && line.Contains("zero 2336-byte bodies"));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.partial*"));
    }

    [Fact]
    public async Task StrongTargetAndExactSizeAreRequired()
    {
        using var fixture = new Fixture(); string path = fixture.WriteBaseline();
        var target = Target(Cleared(fixture.Baseline, 72, 211));
        Assert.False(await Try(path, fixture, target with { Md5 = null, Sha1 = null }));
        Assert.False(await Try(path, fixture, target with { Size = target.Size + 2352 }));
        Assert.Equal(fixture.Baseline, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(15)] // Unsupported logical mode.
    [InlineData(12)] // Noncanonical address in a zero-payload frame.
    [InlineData(2076)] // Existing noncanonical protection is stronger than this hypothesis.
    [InlineData(116)] // Live nonzero payload may not be erased.
    public async Task UnsupportedOrNoncanonicalSourceAndLivePayloadArePreserved(int field)
    {
        using var fixture = new Fixture(); byte[] baseline = (byte[])fixture.Baseline.Clone();
        baseline[100 * 2352 + field] ^= 1;
        string path = fixture.WriteBaseline(baseline);
        byte[] expected = Cleared(baseline, 72, 211);
        Assert.False(await Iso2BinService.TryMatchMode1ZeroBodyIntervalAsync(path, baseline.Length / 2352,
            Target(expected), Crc32.Compute(baseline), null, CancellationToken.None));
        Assert.Equal(baseline, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.raw-profile-candidate"));
    }

    [Fact]
    public async Task TerminalRunIsOutsideThisInteriorModel()
    {
        using var fixture = new Fixture(runCount: 568);
        string path = fixture.WriteBaseline();
        Assert.False(await Try(path, fixture, Target(Cleared(fixture.Baseline, 72, 211))));
        Assert.Equal(fixture.Baseline, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforeOrDuringMaterializationLeavesBaselineUntouched(bool materializing)
    {
        using var fixture = new Fixture(); string path = fixture.WriteBaseline();
        using var cancel = new CancellationTokenSource(); bool reached = false;
        var progress = new Capture([], line =>
        {
            if (line.StartsWith(materializing ? "Mode 1 CRC candidate:" : "Mode 1 zero-body interval:"))
            { reached = true; cancel.Cancel(); }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Iso2BinService.TryMatchMode1ZeroBodyIntervalAsync(
            path, fixture.Baseline.Length / 2352, Target(Cleared(fixture.Baseline, 72, 211)),
            Crc32.Compute(fixture.Baseline), progress, cancel.Token));
        Assert.True(reached); Assert.Equal(fixture.Baseline, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.raw-profile-candidate"));
    }

    [Fact]
    public async Task MaterializedCandidateIsStronglyRecheckedAfterVirtualVerification()
    {
        using var fixture = new Fixture(); string path = fixture.WriteBaseline();
        // Simulate a source change after the virtual screen. Its CRC is unchanged,
        // so only rechecking the actual candidate's strong hashes can reject it.
        byte[] changed = (byte[])fixture.Baseline.Clone(); changed[20 * 2352 + 17] ^= 1;
        uint originalCrc = Crc32.Compute(fixture.Baseline), changedCrc = Crc32.Compute(changed);
        var effects = new uint[32]; int correction = 20 * 2352 + 100;
        for (int bit = 0; bit < 32; bit++)
        {
            changed[correction + bit / 8] ^= (byte)(1 << (bit % 8));
            effects[bit] = Crc32.Compute(changed) ^ changedCrc;
            changed[correction + bit / 8] ^= (byte)(1 << (bit % 8));
        }
        uint solution = Assert.Single(Iso2BinService.SolveMode1ProfileBits(effects, originalCrc ^ changedCrc));
        for (int bit = 0; bit < 32; bit++) if ((solution & (1u << bit)) != 0)
            changed[correction + bit / 8] ^= (byte)(1 << (bit % 8));
        Assert.Equal(originalCrc, Crc32.Compute(changed));
        bool altered = false;
        var progress = new Capture([], line =>
        {
            if (line.StartsWith("Mode 1 CRC candidate:")) { File.WriteAllBytes(path, changed); altered = true; }
        });
        Assert.False(await Iso2BinService.TryMatchMode1ZeroBodyIntervalAsync(path, fixture.Baseline.Length / 2352,
            Target(Cleared(fixture.Baseline, 72, 211)), originalCrc, progress, CancellationToken.None));
        Assert.True(altered); Assert.Equal(changed, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.raw-profile-candidate"));
    }

    [Fact]
    public void GeometryAndAllocationBudgetsDeclineBeforeLargeCandidateAllocation()
    {
        Assert.True(Iso2BinService.Mode1ZeroBodyIntervalFitsBudget(6001));
        Assert.False(Iso2BinService.Mode1ZeroBodyIntervalFitsBudget(65536));
        Assert.False(Iso2BinService.Mode1ZeroBodyIntervalFitsBudget(0));
        bool Search(params Iso2BinService.Mode1ZeroBodyRun[] runs)
            => Iso2BinService.TryFindMode1ZeroBodyIntervals(200000L * 2352, 1, runs, out _);
        Assert.False(Search(new Iso2BinService.Mode1ZeroBodyRun(32, new uint[65537])));
        Assert.False(Search(new Iso2BinService.Mode1ZeroBodyRun(32, new uint[63])));
        Assert.False(Search(new(32, new uint[65536]), new(65568, new uint[65536]), new(131104, new uint[64])));
        Assert.False(Search(new(32, new uint[64]), new(64, new uint[64])));
        Assert.False(Search(Enumerable.Range(0, 129).Select(index => new Iso2BinService.Mode1ZeroBodyRun(32 + index * 64, new uint[64])).ToArray()));
        // Repeated syndromes exceed the candidate/degeneracy bounds; no partial answer escapes.
        Assert.False(Iso2BinService.TryFindMode1ZeroBodyIntervals(600L * 2352, 0,
            [new(32, new uint[512])], out var intervals));
        Assert.Empty(intervals);
    }

    [Fact]
    public async Task ActualSmallCrcCollisionIsRejectedBeforeMaterialization()
    {
        using var fixture = new Fixture(runCount: 1024, sectors: 1100);
        var pair = FindCollision(fixture.Baseline, 32, 1024);
        byte[] expected = Cleared(fixture.Baseline, pair.First.Start, pair.First.Count);
        byte[] wrong = Cleared(fixture.Baseline, pair.Second.Start, pair.Second.Count);
        Assert.Equal(Crc32.Compute(expected), Crc32.Compute(wrong));
        Assert.NotEqual(Convert.ToHexString(MD5.HashData(expected)), Convert.ToHexString(MD5.HashData(wrong)));
        var logs = new List<string>();
        await new Iso2BinService().ConvertAsync(fixture.Input, fixture.Output, Iso2BinModeSelection.Mode1,
            target: Target(expected), activity: new Capture(logs));
        Assert.Equal(expected, File.ReadAllBytes(fixture.Output));
        Assert.Contains(logs, line => line.Contains("rejected by virtual full-image hashes"));
        Assert.Single(logs, line => line.StartsWith("Mode 1 CRC candidate:") && line.Contains("zero 2336-byte bodies"));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.partial*"));
    }

    private static (Iso2BinService.Mode1ZeroBodyInterval First, Iso2BinService.Mode1ZeroBodyInterval Second)
        FindCollision(byte[] baseline, int start, int count)
    {
        // Construct a genuine collision between two different candidate images.
        // Endpoint discovery below is independent of the production dictionary search.
        var prefixes = new uint[count + 1]; var step = Crc32.CreateShiftOperator(2352).CreateByteTables();
        uint[] basis = Enumerable.Range(0, 32).Select(bit => 1u << bit).ToArray();
        for (int consumed = 1; consumed <= count; consumed++)
        {
            var before = baseline.AsSpan((start + count - consumed) * 2352, 2352);
            byte[] after = before.ToArray(); after.AsSpan(16).Clear();
            uint delta = Crc32.Compute(before) ^ Crc32.Compute(after), effect = 0;
            for (int bit = 0; bit < 32; bit++) if ((delta & (1u << bit)) != 0) effect ^= basis[bit];
            prefixes[consumed] = prefixes[consumed - 1] ^ effect;
            for (int bit = 0; bit < 32; bit++) basis[bit] = Crc32.ShiftOperator.ApplyByteTables(step, basis[bit]);
        }
        var seen = new Dictionary<uint, Iso2BinService.Mode1ZeroBodyInterval>();
        for (int end = 1; end <= count; end++)
            for (int begin = 0; begin < end; begin++)
            {
                uint delta = prefixes[end] ^ prefixes[begin];
                var interval = new Iso2BinService.Mode1ZeroBodyInterval(start + count - end, end - begin);
                if (seen.TryGetValue(delta, out var other) && other != interval) return (other, interval);
                seen.TryAdd(delta, interval);
            }
        throw new InvalidOperationException("The fixed fixture must contain an actual CRC collision.");
    }

    private static Task<bool> Try(string path, Fixture fixture, HashTarget target)
        => Iso2BinService.TryMatchMode1ZeroBodyIntervalAsync(path, fixture.Baseline.Length / 2352,
            target, Crc32.Compute(fixture.Baseline), null, CancellationToken.None);
    private static byte[] Cleared(byte[] baseline, long start, int count)
    {
        byte[] result = (byte[])baseline.Clone();
        for (long lba = start; lba < start + count; lba++) result.AsSpan(checked((int)(lba * 2352 + 16)), 2336).Clear();
        return result;
    }
    private static HashTarget Target(byte[] bytes) => new(bytes.Length, Crc32.Compute(bytes),
        Convert.ToHexString(MD5.HashData(bytes)), Sha1: Convert.ToHexString(SHA1.HashData(bytes)));
    private sealed class Capture(List<string> logs, Action<string>? action = null) : IProgress<string>
    { public void Report(string value) { logs.Add(value); action?.Invoke(value); } }
    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "mode1-zero-interval-" + Guid.NewGuid().ToString("N"));
        internal string Input => Path.Combine(Root, "input.iso");
        internal string Output => Path.Combine(Root, "output.bin");
        internal byte[] Cooked { get; }
        internal byte[] Baseline { get; }
        internal Fixture(int runCount = 512, int sectors = 600)
        {
            Directory.CreateDirectory(Root); Cooked = new byte[sectors * 2048]; new Random(413).NextBytes(Cooked);
            Cooked.AsSpan(32 * 2048, runCount * 2048).Clear();
            Cooked[16 * 2048] = 1; "CD001"u8.CopyTo(Cooked.AsSpan(16 * 2048 + 1)); Cooked[16 * 2048 + 6] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(Cooked.AsSpan(16 * 2048 + 80), (uint)sectors);
            BinaryPrimitives.WriteUInt32BigEndian(Cooked.AsSpan(16 * 2048 + 84), (uint)sectors);
            Baseline = new byte[sectors * 2352];
            for (int lba = 0; lba < sectors; lba++) SkeletonResurrectionService.BuildMode1Sector(lba,
                Cooked.AsSpan(lba * 2048, 2048), Baseline.AsSpan(lba * 2352, 2352));
            File.WriteAllBytes(Input, Cooked);
        }
        internal string WriteBaseline(byte[]? bytes = null) { File.WriteAllBytes(Output, bytes ?? Baseline); return Output; }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
