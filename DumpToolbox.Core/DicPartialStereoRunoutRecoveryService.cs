using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Checksum-guided erasure recovery for a bounded terminal stereo
/// interpolation template. It preserves the complete supplied payload and
/// requires every supplied whole-image hash; this is an error-recreation
/// candidate, not a mastering default.</summary>
internal static class DicPartialStereoRunoutRecoveryService
{
    private const int FirstGood = 2352 - 60;
    private static readonly byte[] Mask = CreateMask();
    private static byte[] CreateMask() { var m = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(m); return m; }
    private static short Sample(byte[] data, int p) => BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(p));
    private static short[] XSamples(short x) => [(short)(x >> 2), (short)(x >> 1), (short)(3 * x >> 2), x, (short)(x >> 1)];
    private static short[] YzSamples(short y, short z) => [(short)(y >> 1), y, (short)((y + z) >> 1), z, (short)(z >> 1)];
    private static readonly int[] XOffsets = [-12, -8, -4, 0, 4];
    private static readonly int[] YzOffsets = [20, 24, 28, 32, 36];

    internal static byte[] BuildTerminal(byte[] before, short x, short y, short z)
    {
        var result = before.ToArray(); Mask.AsSpan(2072).CopyTo(result.AsSpan(2072));
        void Put(int p, int channel, int value)
        {
            p += channel * 2;
            var v = (short)value; result[p] = (byte)((byte)v ^ Mask[p]); result[p + 1] = (byte)((byte)(v >> 8) ^ Mask[p + 1]);
        }
        int left = Sample(Mask, FirstGood);
        for (int step = 1; step <= 4; step++) Put(FirstGood - 16 + step * 4, 0, left * step >> 2);
        for (int n = 1; n < 6; n++)
        {
            int a = Sample(Mask, FirstGood + (n - 1) * 8), b = Sample(Mask, FirstGood + n * 8);
            Put(FirstGood + n * 8 - 4, 0, (a + b) >> 1); Put(FirstGood + n * 8, 0, b);
        }
        int finalLeft = Sample(Mask, FirstGood + 40);
        Put(FirstGood + 44, 0, finalLeft * 3 >> 2); Put(FirstGood + 48, 0, (finalLeft * 3 >> 2) >> 1);
        // The other samples remain the zero hold already established by the
        // supplied payload. The three partial right-channel reads are erasures.
        var xs = XSamples(x); var yz = YzSamples(y, z);
        for (int n = 0; n < 5; n++) { Put(FirstGood + XOffsets[n], 1, xs[n]); Put(FirstGood + YzOffsets[n], 1, yz[n]); }
        return result;
    }

    internal static async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult i, string image,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        if (i.SourceKind != SkeletonSourceKind.DiscImageCreator || i.SectorSize != 2352 || i.BaseLba != 0 || i.SectorCount < 20 ||
            baseline.FileLength != i.SectorCount * 2352 || !uint.TryParse(i.ExpectedImageCrc32, NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out uint wanted) || string.IsNullOrWhiteSpace(i.ExpectedImageMd5) && string.IsNullOrWhiteSpace(i.ExpectedImageSha1)) return null;
        long last = i.SectorCount - 1, previous = last - 1;
        bool Protected(long lba) => i.DicExactRawSectorOverrides?.ContainsKey(lba) == true || i.DicExactMainInfoLbas?.Contains(lba) == true ||
            i.DicExactZeroSectorLbas?.Contains(lba) == true || i.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true;
        if (!i.DicBlockIndicatorLbas.Contains(previous) || !i.DicBlockIndicatorLbas.Contains(last) || Protected(previous) || Protected(last)) return null;
        var first = new byte[2352]; var terminal = new byte[2352];
        long firstOffset = previous * 2352, tailOffset = last * 2352;
        using (var input = File.OpenRead(image)) { input.Position = firstOffset; input.ReadExactly(first); input.ReadExactly(terminal); }
        if ((first[15] & 31) != 2 || (terminal[15] & 31) != 2 || first.AsSpan(16, 2056).ContainsAnyExcept((byte)0) ||
            terminal.AsSpan(16, 8).ContainsAnyExcept((byte)0) || !terminal.AsSpan(2072 - 64, 64).SequenceEqual(Mask.AsSpan(2072 - 64, 64))) return null;
        var firstBase = first.ToArray(); firstBase[15] = 2; firstBase.AsSpan(16).Clear();
        uint initial = Convert.ToUInt32(baseline.Hashes["CRC32"], 16);
        var screen = new ImageCrc32Patches(baseline.FileLength, initial);
        var weights = new Dictionary<long, uint[]>();
        uint[] Weights(long offset, byte before)
        {
            if (weights.TryGetValue(offset, out var existing)) return existing;
            var bits = new uint[8];
            for (int n = 0; n < 8; n++) bits[n] = screen.Calculate([new(offset, [before], [(byte)(before ^ 1 << n)])]) ^ initial;
            var table = new uint[256];
            for (int v = 1; v < 256; v++) { int bit = System.Numerics.BitOperations.TrailingZeroCount((uint)v); table[v] = table[v ^ 1 << bit] ^ bits[bit]; }
            weights[offset] = table; return table;
        }
        foreach (int p in XOffsets.Concat(YzOffsets).Select(n => FirstGood + n + 2))
        { Weights(tailOffset + p, terminal[p]); Weights(tailOffset + p + 1, terminal[p + 1]); }
        var firstMode = Weights(firstOffset + 15, first[15]); var lastMode = Weights(tailOffset + 15, terminal[15]);
        uint Delta(int[] offsets, short[] values, short[] bases)
        {
            uint crc = 0;
            for (int n = 0; n < 5; n++)
            {
                int d = (ushort)(values[n] ^ bases[n]); long pos = tailOffset + FirstGood + offsets[n] + 2;
                crc ^= weights[pos][d & 255] ^ weights[pos + 1][d >> 8];
            }
            return crc;
        }
        var zero = new short[5]; var xLookup = new Dictionary<uint, List<ushort>>();
        for (int v = 0; v < 65536; v++)
        {
            if ((v & 1023) == 0) token.ThrowIfCancellationRequested();
            uint crc = Delta(XOffsets, XSamples((short)v), zero);
            if (!xLookup.TryGetValue(crc, out var list)) xLookup[crc] = list = [];
            list.Add((ushort)v);
        }
        var modes = new List<(int First, int Last)> { (7, 6) };
        for (int a = 1; a < 8; a++) for (int b = 1; b < 8; b++) if (a != 7 || b != 6) modes.Add((a, b));
        int strongChecks = 0; const int maximumStrongChecks = 8;
        string candidate = image + "." + Guid.NewGuid().ToString("N") + ".partial-stereo-candidate";
        progress?.Report("RAW PARTIAL STEREO: Testing a terminal interpolation/zero-hold erasure template. CRC32 identifies bounded partial-sample candidates; at most eight survivors receive complete target-hash checks. Supplied payload bytes are preserved.");
        try
        {
            foreach (var low in new[] { (Y: 255, Z: 0), (Y: 0, Z: 0), (Y: 255, Z: 255), (Y: 0, Z: 255) })
            {
                var baseValues = YzSamples((short)low.Y, (short)low.Z);
                var baseTail = BuildTerminal(terminal, 0, (short)low.Y, (short)low.Z); baseTail[15] = 2;
                uint baseCrc = screen.Calculate([new(firstOffset, first, firstBase), new(tailOffset, terminal, baseTail)]);
                var yzDeltas = new uint[65536];
                for (int v = 0; v < 65536; v++)
                {
                    if ((v & 1023) == 0) token.ThrowIfCancellationRequested();
                    short y = (short)(((v & 255) << 8) | low.Y), z = (short)((v & 0xff00) | low.Z);
                    yzDeltas[v] = Delta(YzOffsets, YzSamples(y, z), baseValues);
                }
                foreach (var flags in modes)
                {
                    uint needed = wanted ^ baseCrc ^ firstMode[flags.First << 5] ^ lastMode[flags.Last << 5];
                    for (int v = 0; v < 65536; v++)
                    {
                        if ((v & 1023) == 0) token.ThrowIfCancellationRequested();
                        if (!xLookup.TryGetValue(needed ^ yzDeltas[v], out var xs)) continue;
                        foreach (ushort x in xs)
                        {
                            short y = (short)(((v & 255) << 8) | low.Y), z = (short)((v & 0xff00) | low.Z);
                            var after = BuildTerminal(terminal, (short)x, y, z); after[15] = (byte)(2 | flags.Last << 5);
                            var beforeLast = firstBase.ToArray(); beforeLast[15] = (byte)(2 | flags.First << 5);
                            ImageBytePatch[] patches = [new(firstOffset, first, beforeLast), new(tailOffset, terminal, after)];
                            if (screen.Calculate(patches) != wanted) continue;
                            await new DicLogImportService().MaterializeJolietPreviewAsync(image, candidate,
                                new(new(true, 0, 0, 0, "partial terminal stereo erasures", []), patches), cancellationToken: token);
                            var h = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
                            bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || h.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
                            strongChecks++;
                            if (h.FileLength == baseline.FileLength && Match("CRC32", i.ExpectedImageCrc32) && Match("MD5", i.ExpectedImageMd5) && Match("SHA-1", i.ExpectedImageSha1))
                            {
                                token.ThrowIfCancellationRequested(); File.Move(candidate, image, true);
                                progress?.Report($"RAW PARTIAL STEREO MATCHED: Terminal partial reads and interpolation match every supplied target hash ({strongChecks} complete check(s)); source payloads are unchanged.");
                                return h with { FilePath = image };
                            }
                            if (strongChecks >= maximumStrongChecks) { progress?.Report("RAW PARTIAL STEREO: Complete-hash check limit reached; no unverified sample values were applied."); return null; }
                        }
                    }
                }
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
