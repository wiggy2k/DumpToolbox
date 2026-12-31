using System.Security.Cryptography;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    internal sealed record Mode1ZeroBodyRun(long Start, uint[] Deltas);
    internal readonly record struct Mode1ZeroBodyInterval(long Start, int Count);

    // Candidate patches retain two raw frames plus object/list overhead per sector.
    // Reserve the other half of the 256 MiB budget for the bounded solver, hash
    // buffers and candidate materialization. No per-offset CRC shift cache is used.
    internal static bool Mode1ZeroBodyIntervalFitsBudget(int count)
        => count > 0 && count * (2L * RawSectorSize + 192) <= 128L * 1024 * 1024;

    // Target-driven reconstruction hypothesis, not an authoring-software default.
    // A cooked zero run alone cannot prove which protection fields were stored.
    internal static async Task<bool> TryMatchMode1ZeroBodyIntervalAsync(string path, long sectors,
        HashTarget target, uint baselineCrc, IProgress<string>? activity, CancellationToken ct)
    {
        if (sectors < 19 || target.Size != sectors * RawSectorSize ||
            target.NormalizedMd5 is null && target.NormalizedSha1 is null) return false;
        var runs = new List<Mode1ZeroBodyRun>();
        long start = -1; int count = 0, total = 0;
        var deltas = new List<uint>();
        bool Flush(long end)
        {
            if (count is >= 64 and <= 65536 && start >= 16 && end < sectors)
            {
                if (runs.Count >= 128 || total + count > 131072) return false;
                runs.Add(new(start, deltas.ToArray())); total += count;
            }
            start = -1; count = 0; deltas.Clear(); return true;
        }
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024))
        {
            if (input.Length != target.Size) return false;
            var frame = new byte[RawSectorSize]; var canonical = new byte[RawSectorSize];
            for (long lba = 0; lba < sectors; lba++)
            {
                if ((lba & 255) == 0) ct.ThrowIfCancellationRequested();
                input.ReadExactly(frame);
                if (frame[15] != 1) return false;
                if (frame.AsSpan(16, CookedSectorSize).IndexOfAnyExcept((byte)0) >= 0)
                {
                    if (!Flush(lba)) return false;
                    continue;
                }
                // Preserve stronger noncanonical source framing/protection.
                SkeletonResurrectionService.BuildMode1Sector(lba, frame.AsSpan(16, CookedSectorSize), canonical);
                if (!frame.AsSpan().SequenceEqual(canonical)) return false;
                if (start < 0) start = lba;
                count++;
                if (count <= 65536)
                {
                    uint before = Crc32.Compute(frame); frame.AsSpan(16).Clear();
                    deltas.Add(before ^ Crc32.Compute(frame));
                }
                else deltas.Clear();
            }
            if (!Flush(sectors)) return false;
        }
        if (!TryFindMode1ZeroBodyIntervals(target.Size, baselineCrc ^ target.Crc32, runs,
                out var intervals, ct)) return false;
        var bounded = intervals.Where(interval => Mode1ZeroBodyIntervalFitsBudget(interval.Count)).ToArray();
        if (bounded.Length == 0) return false;
        activity?.Report($"Mode 1 zero-body interval: {bounded.Length} bounded CRC candidate(s); screening every supplied full-image hash without writing candidates.");
        var verified = await VerifyMode1ZeroBodyIntervalsAsync(path, target, bounded, activity, ct);
        foreach (var interval in verified)
        {
            ct.ThrowIfCancellationRequested();
            var patches = new List<ImageBytePatch>(interval.Count);
            using (var input = File.OpenRead(path))
            {
                input.Position = interval.Start * RawSectorSize;
                var canonical = new byte[RawSectorSize];
                for (int index = 0; index < interval.Count; index++)
                {
                    ct.ThrowIfCancellationRequested(); var before = new byte[RawSectorSize]; input.ReadExactly(before);
                    long lba = interval.Start + index;
                    if (before[15] != 1 || before.AsSpan(16, CookedSectorSize).IndexOfAnyExcept((byte)0) >= 0) return false;
                    SkeletonResurrectionService.BuildMode1Sector(lba, before.AsSpan(16, CookedSectorSize), canonical);
                    if (!before.AsSpan().SequenceEqual(canonical)) return false;
                    var after = (byte[])before.Clone(); after.AsSpan(16).Clear();
                    patches.Add(new(lba * RawSectorSize, before, after));
                }
            }
            // The virtual screen does not authorize an in-place commit. The
            // existing acceptance path rehashes the actual separate candidate.
            if (await AcceptMode1RawPatchesAsync(path, target, patches,
                $"{interval.Count} zero 2336-byte bodies with preserved headers at LBA {interval.Start}", activity, ct)) return true;
        }
        return false;
    }

    internal static bool TryFindMode1ZeroBodyIntervals(long imageLength, uint desiredDelta,
        IReadOnlyList<Mode1ZeroBodyRun> runs, out IReadOnlyList<Mode1ZeroBodyInterval> intervals,
        CancellationToken ct = default)
    {
        intervals = [];
        if (imageLength < 19L * RawSectorSize || imageLength % RawSectorSize != 0 || runs.Count is 0 or > 128) return false;
        long total = 0, previousEnd = 0;
        foreach (var run in runs)
        {
            if (run.Deltas.Length is < 64 or > 65536 || run.Start < 16 || run.Start < previousEnd ||
                run.Start + run.Deltas.Length >= imageLength / RawSectorSize) return false;
            previousEnd = run.Start + run.Deltas.Length; total += run.Deltas.Length;
            if (total > 131072) return false;
        }
        var found = new List<Mode1ZeroBodyInterval>();
        var step = Crc32.CreateShiftOperator(RawSectorSize).CreateByteTables();
        foreach (var run in runs)
        {
            ct.ThrowIfCancellationRequested();
            long end = run.Start + run.Deltas.Length;
            uint wanted = Crc32.CreateInverseShiftOperator(imageLength - end * RawSectorSize).Apply(desiredDelta);
            uint[] basis = Enumerable.Range(0, 32).Select(bit => 1u << bit).ToArray();
            uint prefix = 0; var prior = new Dictionary<uint, List<int>> { [0] = [0] };
            for (int consumed = 1; consumed <= run.Deltas.Length; consumed++)
            {
                if ((consumed & 255) == 0) ct.ThrowIfCancellationRequested();
                uint value = run.Deltas[run.Deltas.Length - consumed], effect = 0;
                for (int bit = 0; bit < 32; bit++) if ((value & (1u << bit)) != 0) effect ^= basis[bit];
                prefix ^= effect;
                if (prior.TryGetValue(prefix ^ wanted, out var offsets))
                    foreach (int offset in offsets)
                    {
                        if (found.Count >= 16) return false;
                        found.Add(new(end - consumed, consumed - offset));
                    }
                if (!prior.TryGetValue(prefix, out var current)) prior[prefix] = current = [];
                if (current.Count >= 16) return false;
                current.Add(consumed);
                // One rolling basis replaces a large per-frame shift-operator cache.
                for (int bit = 0; bit < 32; bit++) basis[bit] = Crc32.ShiftOperator.ApplyByteTables(step, basis[bit]);
            }
        }
        intervals = found; return found.Count > 0;
    }

    private static async Task<IReadOnlyList<Mode1ZeroBodyInterval>> VerifyMode1ZeroBodyIntervalsAsync(
        string path, HashTarget target, IReadOnlyList<Mode1ZeroBodyInterval> intervals,
        IProgress<string>? activity, CancellationToken ct)
    {
        var states = intervals.Select(interval => new Mode1ZeroBodyHashState(interval, target)).ToArray();
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                RawSectorSize * 256, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length != target.Size) return [];
            var buffer = new byte[RawSectorSize * 256]; var zero = new byte[RawSectorSize]; long lba = 0;
            while (input.Position < input.Length)
            {
                ct.ThrowIfCancellationRequested(); int length = (int)Math.Min(buffer.Length, input.Length - input.Position);
                await input.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
                for (int offset = 0; offset < length; offset += RawSectorSize, lba++)
                {
                    if (buffer[offset + 15] != 1) return [];
                    bool replace = states.Any(state => lba >= state.Interval.Start && lba < state.Interval.Start + state.Interval.Count);
                    if (replace)
                    {
                        if (buffer.AsSpan(offset + 16, CookedSectorSize).IndexOfAnyExcept((byte)0) >= 0) return [];
                        buffer.AsSpan(offset, 16).CopyTo(zero);
                    }
                    foreach (var state in states)
                        if (lba >= state.Interval.Start && lba < state.Interval.Start + state.Interval.Count) state.Append(zero);
                        else state.Append(buffer.AsSpan(offset, RawSectorSize));
                }
            }
            var matches = new List<Mode1ZeroBodyInterval>();
            foreach (var state in states)
                if (state.Matches(target)) matches.Add(state.Interval);
                else activity?.Report($"Mode 1 zero-body interval at LBA {state.Interval.Start}, count {state.Interval.Count}: rejected by virtual full-image hashes.");
            return matches;
        }
        finally { foreach (var state in states) state.Dispose(); }
    }

    private sealed class Mode1ZeroBodyHashState(Mode1ZeroBodyInterval interval, HashTarget target) : IDisposable
    {
        internal Mode1ZeroBodyInterval Interval { get; } = interval;
        private readonly IncrementalHash? _md5 = target.NormalizedMd5 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private readonly IncrementalHash? _sha1 = target.NormalizedSha1 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        private uint _crc;
        private long _bytes;
        internal void Append(ReadOnlySpan<byte> bytes) { _bytes += bytes.Length; _crc = Crc32.Compute(bytes, _crc); _md5?.AppendData(bytes); _sha1?.AppendData(bytes); }
        internal bool Matches(HashTarget target)
            => _bytes == target.Size && _crc == target.Crc32 &&
               (_md5 is null || Convert.ToHexString(_md5.GetHashAndReset()).Equals(target.NormalizedMd5, StringComparison.OrdinalIgnoreCase)) &&
               (_sha1 is null || Convert.ToHexString(_sha1.GetHashAndReset()).Equals(target.NormalizedSha1, StringComparison.OrdinalIgnoreCase));
        public void Dispose() { _md5?.Dispose(); _sha1?.Dispose(); }
    }
}
