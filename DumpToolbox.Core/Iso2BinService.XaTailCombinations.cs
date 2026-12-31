using System.Numerics;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    // Additional finite, geometry-derived hypotheses. All callbacks go through
    // the same CRC assertion and every supplied strong hash as the older search.
    private sealed class XaTailCombinationSearch(
        string path, int sectors, int blankTail, uint targetCrc,
        Func<int, byte, uint> atMode, Func<int, uint, uint> atEdit,
        Func<uint, bool, uint> difference, Func<uint, uint> shift,
        Func<XaSubmodeProfile, XaRange[], (int Lba, uint Xor)?, Dictionary<int, uint>?, Task<bool>> verify,
        IProgress<string>? activity, CancellationToken ct)
    {
        private readonly record struct Variant(byte Mode, bool Edc = true)
        {
            public uint Header => (uint)Mode << 16;
            public bool Form2 => (Mode & 32) != 0;
        }

        private static readonly Variant[] Common =
        [new(0), new(8), new(9), new(0x88), new(0x89), new(0x20), new(0x20, false), new(0x28), new(0x28, false)];
        private static readonly byte[] FlagXors = [1, 8, 9, 0x80, 0x81, 0x88, 0x89];
        private readonly Dictionary<int, TailData> dataCache = [];
        private readonly Dictionary<(int Start, int Count, int Period), CrcBasis> periodCache = [];
        private readonly Dictionary<(uint Header, bool Edc), uint> deltaCache = [];
        private Dictionary<uint, long>? flagIndex;
        private readonly Dictionary<uint, List<long>> flagCollisions = [];
        private long layouts;
        private int profilesChecked;

        private uint Delta(uint header, bool edc)
        {
            if (!deltaCache.TryGetValue((header, edc), out uint delta))
                deltaCache[(header, edc)] = delta = difference(header, edc);
            return delta;
        }

        private sealed class TailData(int start, bool[] zero, int[] nonzeroPrefix, uint[] maskPrefix,
            Dictionary<Variant, uint[]> prefixes)
        {
            public int Start { get; } = start;
            public bool[] Zero { get; } = zero;
            public int[] NonzeroPrefix { get; } = nonzeroPrefix;
            public uint[] MaskPrefix { get; } = maskPrefix;
            public Dictionary<Variant, uint[]> Prefixes { get; } = prefixes;
            public int Length => Zero.Length;
            public bool Blank(int first, int count) => count == 0 ||
                NonzeroPrefix[first - Start + count] == NonzeroPrefix[first - Start];
        }

        private static int CoreEnd(XaSubmodeProfile p) => Math.Max(17,
            (p.FileEnds ?? []).Concat(p.RecordEnds ?? []).DefaultIfEmpty(16).Max() + 1);

        private async Task<TailData> Data(XaSubmodeProfile p)
        {
            int start = Math.Clamp(Math.Min(CoreEnd(p), sectors - blankTail), 0, sectors);
            if (dataCache.TryGetValue(start, out var cached)) return cached;
            var zero = new bool[sectors - start];
            var nonzero = new int[zero.Length + 1];
            await using (var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan, RawSectorSize * BatchSectors))
            {
                input.Position = (long)start * RawSectorSize;
                byte[] buffer = new byte[RawSectorSize * BatchSectors];
                for (int first = start; first < sectors;)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = Math.Min(BatchSectors, sectors - first);
                    await ReadExactlyAsync(input, buffer.AsMemory(0, count * RawSectorSize), ct);
                    for (int i = 0; i < count; i++)
                    {
                        int at = first + i - start;
                        zero[at] = buffer.AsSpan(i * RawSectorSize + 24, CookedSectorSize).IndexOfAnyExcept((byte)0) < 0;
                        nonzero[at + 1] = nonzero[at] + (zero[at] ? 0 : 1);
                    }
                    first += count;
                }
            }
            var prefixes = new Dictionary<Variant, uint[]>();
            foreach (var v in Common)
            {
                uint weight = Delta(v.Header, v.Edc);
                var prefix = new uint[zero.Length + 1];
                for (int n = 1; n < prefix.Length; n++)
                {
                    if ((n & 4095) == 0) ct.ThrowIfCancellationRequested();
                    prefix[n] = prefix[n - 1] ^ weight;
                    weight = shift(weight);
                }
                prefixes[v] = prefix;
            }
            var mask = new uint[zero.Length + 1];
            for (int n = 1; n < mask.Length; n++)
                mask[n] = mask[n - 1] ^ (zero[zero.Length - n] ? atMode(sectors - n, 0) : 0);
            return dataCache[start] = new(start, zero, nonzero, mask, prefixes);
        }

        private uint[] Undo(XaSubmodeProfile p, TailData d)
        {
            var result = new uint[d.Length + 1];
            for (int n = 1; n < result.Length; n++)
            {
                if ((n & 4095) == 0) ct.ThrowIfCancellationRequested();
                result[n] = result[n - 1] ^ atMode(sectors - n, p.Submodes[sectors - n]);
            }
            return result;
        }

        private static XaRange Range(int start, int count, Variant v) => new(start, count, v.Header, v.Edc);
        private uint Contribution(TailData d, Variant v, int start, int count) =>
            d.Prefixes[v][sectors - start] ^ d.Prefixes[v][sectors - start - count];

        private bool Predict(TailData d, uint crc, uint[] undo, XaRange[] ranges, out uint predicted)
        {
            predicted = crc;
            foreach (var r in ranges)
            {
                if (r.Count == 0) continue;
                var v = new Variant((byte)(r.Header >> 16), r.Edc);
                if (v.Form2 && !d.Blank(r.Start, r.Count)) return false;
                predicted ^= undo[sectors - r.Start] ^ undo[sectors - r.Start - r.Count] ^ Contribution(d, v, r.Start, r.Count);
            }
            return true;
        }

        private async Task<bool> Check(XaSubmodeProfile p, TailData d, uint crc, uint[] undo, XaRange[] ranges)
        {
            ct.ThrowIfCancellationRequested(); layouts++;
            return Predict(d, crc, undo, ranges, out uint predicted) && predicted == targetCrc &&
                await verify(p, ranges, null, null);
        }

        public async Task<bool> SearchProfileAsync(XaSubmodeProfile p, uint crc)
        {
            if ((profilesChecked++ & 63) == 0)
                activity?.Report($"Expanded XA combinations: profile {profilesChecked:N0}; {layouts:N0} fixed layouts screened; payload-preserving tails, independent EDC runs, periodic flags and joint header corrections.");
            int core = Math.Min(sectors, CoreEnd(p));
            var d = await Data(p);
            if (core == sectors && blankTail == 0) return false;
            var undo = Undo(p, d);
            if (await PayloadTails(p, d, crc, undo, core)) return true;
            if (blankTail > 0)
            {
                EnsureFlagIndex(p, d);
                foreach (var plan in BlankPlans(p, d, crc, undo))
                {
                    uint wanted = plan.Crc ^ targetCrc;
                    if (!flagIndex!.TryGetValue(wanted, out long code)) continue;
                    if (await Flag(code, plan)) return true;
                    if (flagCollisions.TryGetValue(wanted, out var collisions))
                        foreach (long other in collisions) if (await Flag(other, plan)) return true;
                }
            }
            if (await Cadence(p, d, crc, undo, core)) return true;
            if (await ThreeRuns(p, d, crc, undo, core)) return true;
            if (await Periodic(p, d, crc, undo, core)) return true;
            return false;

            async Task<bool> Flag(long code, TailPlan plan)
            {
                int lba = (int)(code >> 3);
                int start = plan.Ranges.Where(r => r.Count > 0).Min(r => r.Start);
                if (lba >= start || (p.Submodes[lba] & 32) != 0) return false;
                return await verify(p, plan.Ranges, (lba, (uint)FlagXors[(int)(code & 7)] << 16), null);
            }
        }

        private async Task<bool> PayloadTails(XaSubmodeProfile p, TailData d, uint crc, uint[] undo, int core)
        {
            int length = sectors - core;
            if (length == 0) return false;
            int lastNonzero = sectors - 1;
            while (lastNonzero >= core && d.Zero[lastNonzero - d.Start]) lastNonzero--;
            // These cumulative contributions describe DATA on nonzero sectors,
            // zero submode on zero sectors; payload bytes are never replaced.
            uint clear = crc ^ undo[length];
            int[] heads = new[] { 0, 1, 2, 150, 152, 300,
                p.VolumeSectors >= core && p.VolumeSectors <= sectors ? (int)Math.Min((long)p.VolumeSectors - core + 150, sectors - core) : 150 }.Distinct().ToArray();
            for (int suffix = 0; suffix <= Math.Min(blankTail, length); suffix++)
            foreach (var tail in suffix == 0 ? Common.Take(1) : Common.Where(v => v.Form2))
            foreach (int requested in heads)
            {
                ct.ThrowIfCancellationRequested();
                int head = Math.Min(requested, length - suffix);
                uint mask = d.MaskPrefix[length] ^ d.MaskPrefix[suffix]; // Retained Form 1 body.
                mask ^= d.MaskPrefix[length] ^ d.MaskPrefix[length - head]; // Force DATA on the leading run.
                uint predicted = clear ^ mask ^ (suffix == 0 ? 0 : d.Prefixes[tail][suffix]);
                if (predicted == targetCrc && await verify(p, PayloadRanges(d, core, head, suffix, tail), null, null)) return true;
                foreach (int site in new[] { lastNonzero, sectors - suffix - 1 }.Distinct())
                {
                    if (site < core || site >= sectors - suffix) continue;
                    byte old = site < core + head || !d.Zero[site - d.Start] ? (byte)8 : (byte)0;
                    foreach (byte end in new byte[] { 0x88, 0x89 })
                    {
                        uint xor = (uint)(old ^ end) << 16;
                        if ((predicted ^ atEdit(site, xor)) == targetCrc &&
                            await verify(p, PayloadRanges(d, core, head, suffix, tail), (site, xor), null)) return true;
                    }
                }
            }
            return false;
        }

        private XaRange[] PayloadRanges(TailData d, int core, int head, int suffix, Variant tail)
        {
            var ranges = new List<XaRange>();
            for (int first = core; first < sectors - suffix;)
            {
                byte mode = first < core + head || !d.Zero[first - d.Start] ? (byte)8 : (byte)0;
                int end = first + 1;
                while (end < sectors - suffix && (end < core + head || !d.Zero[end - d.Start] ? 8 : 0) == mode) end++;
                ranges.Add(Range(first, end - first, new(mode))); first = end;
            }
            if (suffix > 0) ranges.Add(Range(sectors - suffix, suffix, tail));
            return ranges.ToArray();
        }

        private IEnumerable<int> Anchors(XaSubmodeProfile p, int core) =>
            new[] { core, p.VolumeSectors, sectors - blankTail }.Where(s => s >= core && s < sectors).Distinct();

        private async Task<bool> Cadence(XaSubmodeProfile p, TailData d, uint crc, uint[] undo, int core)
        {
            foreach (int start in Anchors(p, core))
            foreach (int firstCount in new[] { 150, p.VolumeSectors >= start && p.VolumeSectors <= sectors ? (int)Math.Min((long)p.VolumeSectors - start + 150, sectors - start) : 150 }.Distinct())
            foreach (int middleCount in new[] { 150, 300 })
            {
                int lastCount = sectors - start - firstCount - middleCount - 2;
                if (lastCount is not (150 or 300)) continue;
                foreach (var a in Common.Take(2))
                foreach (var b in Common.Where(v => v.Form2))
                foreach (var c in Common.Take(2))
                foreach (var e in Common.Where(v => v.Form2))
                    if (await Check(p, d, crc, undo,
                        [Range(start, firstCount, a), Range(start + firstCount, middleCount, b),
                         Range(start + firstCount + middleCount, 2, c), Range(sectors - lastCount, lastCount, e)])) return true;
            }
            return false;
        }

        private async Task<bool> ThreeRuns(XaSubmodeProfile p, TailData d, uint crc, uint[] undo, int core)
        {
            foreach (int start in Anchors(p, core))
            {
                int length = sectors - start;
                foreach (var a in Common)
                foreach (var b in Common)
                for (int split = 0; split <= length; split++)
                {
                    if (a == b && split != 0) continue;
                    if (await Check(p, d, crc, undo,
                        [Range(start, split, a), Range(start + split, length - split, b)])) return true;
                }
                uint wanted = targetCrc ^ crc ^ undo[length];
                foreach (var b in Common)
                foreach (var c in Common)
                {
                    if (b == c) continue; // Already a two-run search.
                    var right = new Dictionary<uint, List<int>>();
                    for (int y = 1; y < length; y++)
                    {
                        if ((y & 4095) == 0) ct.ThrowIfCancellationRequested();
                        if (c.Form2 && !d.Blank(sectors - y, y)) continue;
                        uint key = d.Prefixes[b][y] ^ d.Prefixes[c][y];
                        if (!right.TryGetValue(key, out var values)) right[key] = values = [];
                        values.Add(y);
                    }
                    foreach (var a in Common)
                    {
                        if (a == b) continue;
                        for (int x = 1; x < length; x++)
                        {
                            if ((x & 4095) == 0) ct.ThrowIfCancellationRequested();
                            if (a.Form2 && !d.Blank(start, length - x)) continue;
                            uint key = wanted ^ d.Prefixes[a][length] ^ d.Prefixes[a][x] ^ d.Prefixes[b][x];
                            if (!right.TryGetValue(key, out var positions)) continue;
                            foreach (int y in positions)
                            {
                                if (y >= x || b.Form2 && !d.Blank(sectors - x, x - y)) continue;
                                if (await verify(p, [Range(start, length - x, a), Range(sectors - x, x - y, b),
                                    Range(sectors - y, y, c)], null, null)) return true;
                            }
                        }
                    }
                }
            }
            return false;
        }

        private async Task<bool> Periodic(XaSubmodeProfile p, TailData d, uint crc, uint[] undo, int core)
        {
            var starts = new[] { (long)p.VolumeSectors, (long)p.VolumeSectors + 150, (long)p.VolumeSectors + 152 }
                .Concat(Enumerable.Range(0, 33).Select(n => (long)core + n)).Where(n => n >= core && n < sectors).Select(n => (int)n).Distinct();
            foreach (int suffix in new[] { 0, 2, 150, 300, Math.Min(blankTail, sectors - core) }.Distinct())
            {
                if (suffix > blankTail || suffix > sectors - core) continue;
                int bodyEnd = sectors - suffix;
                foreach (int start in starts)
                foreach (int count in new[] { 150, 152, bodyEnd - start }.Distinct())
                {
                    if (count < 4 || start + (long)count > bodyEnd) continue;
                    foreach (int period in new[] { 16, 11, 27 }.Concat(Enumerable.Range(2, 31)).Distinct())
                    {
                        if (count < 2 * period) continue;
                        ct.ThrowIfCancellationRequested();
                        var key = (start, count, period);
                        if (!periodCache.TryGetValue(key, out var basis))
                        {
                            var groups = new uint[period];
                            for (int n = 0; n < count; n++)
                            {
                                if ((n & 4095) == 0) ct.ThrowIfCancellationRequested();
                                groups[n % period] ^= atEdit(start + n, 0x00080000);
                            }
                            periodCache[key] = basis = new(groups);
                        }
                        if (basis.FreeBits > 4) continue;
                        foreach (var leading in Common.Take(2))
                        foreach (int closing in start - core >= 2 ? new[] { 0, 2 } : new[] { 0 })
                        foreach (var close in closing == 0 ? Common.Take(1) : Common.Take(2))
                        foreach (var trailing in Common.Take(2))
                        foreach (var f2 in suffix == 0 ? Common.Take(1) : Common.Where(v => v.Form2))
                        {
                            var ranges = new[] { Range(core, start - core - closing, leading), Range(start - closing, closing, close),
                                Range(start, count, new(0)), Range(start + count, bodyEnd - start - count, trailing),
                                Range(bodyEnd, suffix, f2) };
                            if (!Predict(d, crc, undo, ranges, out uint predicted)) continue;
                            foreach (ulong mask in basis.Solutions(predicted ^ targetCrc))
                            {
                                // Long periods otherwise fit nearly every CRC.
                                // Bound their minority DATA phases, not disc IDs.
                                int set = BitOperations.PopCount(mask);
                                if (set == 0 || set == period) continue; // Uniform runs were already tried.
                                if (period > 16 && Math.Min(set, period - set) > 4) continue;
                                var edits = new Dictionary<int, uint>();
                                for (int n = 0; n < count; n++)
                                    if ((mask & (1ul << (n % period))) != 0) edits[start + n] = 0x00080000;
                                var named = p with { Name = p.Name + $"; periodic DATA bits, period {period}, window {start}+{count}" };
                                if (await verify(named, ranges, null, edits)) return true;
                            }
                        }
                    }
                }
            }
            return false;
        }

        private void EnsureFlagIndex(XaSubmodeProfile p, TailData d)
        {
            if (flagIndex is not null) return;
            activity?.Report("Indexing DATA/EOR/EOF corrections around filesystem and tail boundaries for joint searches.");
            flagIndex = new Dictionary<uint, long>();
            int lastNonzero = sectors - 1;
            while (lastNonzero >= d.Start && d.Zero[lastNonzero - d.Start]) lastNonzero--;
            var sites = (p.ExtentBoundaries ?? []).Concat(p.FileEnds ?? []).Concat(p.RecordEnds ?? [])
                .Concat(new[] { p.VolumeSectors, sectors - blankTail, sectors, lastNonzero })
                .SelectMany(n => new[] { (long)n - 1, n, (long)n + 1 })
                .Where(n => n >= 0 && n < sectors).Select(n => (int)n).Distinct();
            foreach (int lba in sites)
            {
                ct.ThrowIfCancellationRequested();
                for (int j = 0; j < FlagXors.Length; j++)
                {
                    uint crc = atEdit(lba, (uint)FlagXors[j] << 16);
                    long code = ((long)lba << 3) | (uint)j;
                    if (flagIndex.TryAdd(crc, code)) continue;
                    if (!flagCollisions.TryGetValue(crc, out var list)) flagCollisions[crc] = list = [];
                    list.Add(code);
                }
            }
        }

        private sealed record TailPlan(uint Crc, XaRange[] Ranges);
        private IEnumerable<TailPlan> BlankPlans(XaSubmodeProfile p, TailData d, uint crc, uint[] undo)
        {
            for (int mode = 0; mode < 256; mode++)
            foreach (bool edc in (mode & 32) == 0 ? new[] { true } : new[] { true, false })
            {
                uint suffix = 0, step = Delta((uint)mode << 16, edc);
                for (int n = 1; n <= blankTail; n++)
                {
                    if ((n & 4095) == 0) ct.ThrowIfCancellationRequested();
                    suffix = shift(suffix) ^ step;
                    yield return new(crc ^ undo[n] ^ suffix, [new(sectors - n, n, (uint)mode << 16, edc)]);
                }
            }
            foreach (int n in GetXaTailLengths(sectors, p.VolumeSectors, blankTail))
            {
                if (n == 0) continue;
                foreach (var a in Common)
                foreach (var b in Common)
                for (int split = 0; split <= n; split++)
                {
                    if (a == b) continue; // Included in the uniform suffix enumeration.
                    if ((split & 4095) == 0) ct.ThrowIfCancellationRequested();
                    var ranges = new[] { Range(sectors - n, split, a), Range(sectors - n + split, n - split, b) };
                    if (Predict(d, crc, undo, ranges, out uint predicted)) yield return new(predicted, ranges);
                }
                foreach (int last in new[] { 1, 2 }.Where(k => k < n))
                foreach (var a in Common)
                foreach (var b in Common)
                foreach (var c in Common)
                {
                    if (a == b || b == c || n <= last + 1) continue;
                    var ranges = new[] { Range(sectors - n, 1, a), Range(sectors - n + 1, n - 1 - last, b), Range(sectors - last, last, c) };
                    if (Predict(d, crc, undo, ranges, out uint predicted)) yield return new(predicted, ranges);
                    ranges = [Range(sectors - n, n - 1 - last, a), Range(sectors - last - 1, last, b), Range(sectors - 1, 1, c)];
                    if (Predict(d, crc, undo, ranges, out predicted)) yield return new(predicted, ranges);
                }
            }
        }

        public async Task<bool> SearchAllByteJointsAsync(IEnumerable<XaSubmodeProfile> profiles, uint baselineCrc)
        {
            if (blankTail == 0) return false;
            // Exact fallback for arbitrary fields/sites, with a bounded plan
            // table. Batching trades time for memory; it never truncates space.
            activity?.Report("Last joint XA pass: every one-byte Form 1 correction with existing blank-tail layouts; bounded 65,536-plan batches. This pass can be expensive.");
            foreach (var p in profiles)
            {
                ct.ThrowIfCancellationRequested();
                var d = await Data(p); var undo = Undo(p, d);
                uint crc = baselineCrc;
                for (int lba = 0; lba < sectors; lba++)
                {
                    if ((lba & 4095) == 0) ct.ThrowIfCancellationRequested();
                    crc ^= atMode(lba, p.Submodes[lba]);
                }
                var batch = new Dictionary<uint, List<TailPlan>>(); int count = 0, batchNumber = 0;
                foreach (var plan in BlankPlans(p, d, crc, undo))
                {
                    uint wanted = plan.Crc ^ targetCrc;
                    if (!batch.TryGetValue(wanted, out var list)) batch[wanted] = list = [];
                    list.Add(plan); count++;
                    if (count < 65536) continue;
                    if (await Scan()) return true;
                    batch.Clear(); count = 0;
                }
                if (count > 0 && await Scan()) return true;

                async Task<bool> Scan()
                {
                    activity?.Report($"Joint XA byte/tail search: {p.Name}; batch {++batchNumber}, {count:N0} layouts.");
                    var values = new uint[256];
                    for (int lba = 0; lba < sectors; lba++)
                    {
                        if ((lba & 255) == 0) ct.ThrowIfCancellationRequested();
                        if ((p.Submodes[lba] & 32) != 0) continue;
                        for (int field = 0; field < 4; field++)
                        for (int value = 1; value < 256; value++)
                        {
                            if (field == 2 && (value & 32) != 0) continue;
                            int bit = BitOperations.TrailingZeroCount((uint)value);
                            values[value] = values[value & (value - 1)] ^ atEdit(lba, 1u << (field * 8 + bit));
                            if (!batch.TryGetValue(values[value], out var matches)) continue;
                            foreach (var plan in matches)
                            {
                                if (plan.Ranges.Any(r => r.Count > 0 && lba >= r.Start && lba - r.Start < r.Count)) continue;
                                if (await verify(p, plan.Ranges, (lba, (uint)value << (field * 8)), null)) return true;
                            }
                        }
                    }
                    return false;
                }
            }
            return false;
        }

        private sealed class CrcBasis
        {
            private readonly uint[] basis = new uint[32];
            private readonly ulong[] representation = new ulong[32];
            private readonly List<ulong> nulls = [];
            public int FreeBits => nulls.Count;
            public CrcBasis(uint[] columns)
            {
                for (int j = 0; j < columns.Length; j++)
                {
                    uint value = columns[j]; ulong mask = 1ul << j;
                    for (int bit = 31; bit >= 0; bit--)
                    {
                        if ((value & (1u << bit)) == 0) continue;
                        if (basis[bit] == 0) { basis[bit] = value; representation[bit] = mask; break; }
                        value ^= basis[bit]; mask ^= representation[bit];
                    }
                    if (value == 0) nulls.Add(mask);
                }
            }
            public IEnumerable<ulong> Solutions(uint wanted)
            {
                if (FreeBits > 4) yield break;
                ulong solution = 0;
                for (int bit = 31; bit >= 0; bit--)
                {
                    if ((wanted & (1u << bit)) == 0) continue;
                    if (basis[bit] == 0) yield break;
                    wanted ^= basis[bit]; solution ^= representation[bit];
                }
                for (int n = 0; n < 1 << FreeBits; n++)
                {
                    ulong mask = solution;
                    for (int bit = 0; bit < FreeBits; bit++) if ((n & (1 << bit)) != 0) mask ^= nulls[bit];
                    yield return mask;
                }
            }
        }
    }
}
