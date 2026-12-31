using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Hash-verified recovery of sparse 4 KiB page counters in an otherwise
/// blank Mode 1 runout. Recorder identity and all other source data are retained.</summary>
public sealed class Mode1PageCounterTailRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(string imagePath, HashTarget target,
        uint? baselineCrc = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (target.Size <= 0 || target.Size % 2352 != 0 || target.NormalizedMd5 is null && target.NormalizedSha1 is null)
            return null;
        string? candidate = null;
        using var input = File.OpenRead(imagePath);
        if (input.Length != target.Size || input.Length < 32 * 2352) return null;
        long sectors = input.Length / 2352;
        byte[] Read(long lba) { var b = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(b); return b; }
        var pvd = Read(16);
        if (pvd[15] != 1 || pvd[16] != 1 || !pvd.AsSpan(17, 5).SequenceEqual("CD001"u8)) return null;
        long volume = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(96));
        if (volume != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(100)) || volume < 16 ||
            sectors - volume is < 180 or > 512) return null;
        long recorder = -1;
        for (long l = Math.Max(volume + 150, sectors - 8); l < sectors; l++)
        { var f = Read(l); if (f[15] == 1 && f.AsSpan(16, 8).SequenceEqual("RID01\0\0\0"u8)) { recorder = l; break; } }
        if (recorder < 0) return null; // No recorder identity is guessed or generated.
        const int window = 65536, stride = 4096;
        long start = (volume + 150) * 2352;
        if (start + window > recorder * 2352) return null;
        var originals = new Dictionary<long, byte[]>(); var present = new Dictionary<long, byte>();
        for (long l = start / 2352; l <= (start + window - 1) / 2352; l++)
        {
            cancellationToken.ThrowIfCancellationRequested(); var frame = Read(l);
            var canonical = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(l, frame.AsSpan(16, 2048), canonical);
            if (!frame.AsSpan().SequenceEqual(canonical)) return null;
            for (int p = 16; p < 2064; p++) if (frame[p] != 0)
            {
                long at = l * 2352 + p;
                if (at < start || at >= start + window || frame[p] > 15 || (at & 3) != 0 || present.Count >= 16) return null;
                present.Add(at, frame[p]);
            }
            originals.Add(l, frame);
        }
        if (baselineCrc is null)
        {
            var h = await new HashCalculationService().CalculateAsync(imagePath, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            baselineCrc = uint.Parse(h.Hashes["CRC32"], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
        uint initial = baselineCrc.Value;
        var screen = new ImageCrc32Patches(target.Size, initial);
        var blank = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(0, new byte[2048], blank);
        var zeros = new byte[2352];
        var deltas = new Dictionary<(int Byte, int Bit), byte[]>();
        var effects = new Dictionary<(long Offset, int Bit), uint>();
        uint Effect(long offset, int bit)
        {
            if (effects.TryGetValue((offset, bit), out uint found)) return found;
            int at = (int)(offset % 2352);
            if (!deltas.TryGetValue((at, bit), out var delta))
            {
                delta = (byte[])blank.Clone(); delta[at] ^= (byte)(1 << bit);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(delta);
                for (int n = 0; n < delta.Length; n++) delta[n] ^= blank[n];
                deltas.Add((at, bit), delta);
            }
            found = screen.Calculate([new(offset / 2352 * 2352, zeros, delta)]) ^ initial;
            effects.Add((offset, bit), found); return found;
        }
        progress?.Report("RAW PAGE COUNTERS: Testing 4 KiB-spaced 64 KiB buffer residues in the blank runout; recorder bytes are retained and every target hash must match.");
        try
        {
            // The four-byte stamp alignment, phase and initial page are independent.
            // Header/EDC/ECC locations are skipped; canonical framing owns those bytes.
            for (int phase = 0; phase < stride; phase += 4)
            for (int first = 0; first < 16; first++)
            {
                if ((phase & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                uint crc = initial; int seen = 0, changes = 0; bool valid = true;
                var stamps = new List<(long Offset, byte Value)>();
                for (int page = first; page < 16; page++)
                {
                    long offset = start + phase + (page - first) * stride; int at = (int)(offset % 2352);
                    if (at < 16 || at + 4 > 2064) continue;
                    byte before = originals[offset / 2352][at];
                    if (before != 0 && before != page) { valid = false; break; }
                    if (before != 0) seen++;
                    int xor = before ^ page; if (xor == 0) continue;
                    for (int bit = 0; bit < 4; bit++) if ((xor & (1 << bit)) != 0) crc ^= Effect(offset, bit);
                    stamps.Add((offset, (byte)page)); changes++;
                }
                if (!valid || seen != present.Count || changes == 0 || crc != target.Crc32) continue;
                var frames = new Dictionary<long, byte[]>();
                foreach (var stamp in stamps)
                {
                    long l = stamp.Offset / 2352;
                    if (!frames.TryGetValue(l, out var frame)) frames[l] = frame = (byte[])originals[l].Clone();
                    frame[stamp.Offset % 2352] = stamp.Value;
                }
                var patches = new List<ImageBytePatch>();
                foreach (var p in frames)
                { SkeletonResurrectionService.RebuildForm1ProtectionFields(p.Value); patches.Add(new(p.Key * 2352, originals[p.Key], p.Value)); }
                // Recheck the source, rather than promoting a stale CRC preview.
                if (patches.Any(p => !Read(p.Offset / 2352).AsSpan().SequenceEqual(p.Original))) return null;
                candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".page-counter-candidate";
                await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                    new(new(true, 0, 0, 0, "raw runout page counters", []), patches), cancellationToken: cancellationToken);
                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || hashes.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
                if (hashes.FileLength != target.Size || !Match("CRC32", target.Crc32Hex) ||
                    !Match("MD5", target.Md5) || !Match("SHA-1", target.Sha1)) { File.Delete(candidate); candidate = null; continue; }
                cancellationToken.ThrowIfCancellationRequested(); input.Dispose(); File.Move(candidate, imagePath, true); candidate = null;
                progress?.Report($"RAW PAGE COUNTERS MATCHED: phase {phase}, initial page {first}; size and every supplied hash match. Recorder identity and unrelated source bytes were retained.");
                return hashes with { FilePath = imagePath };
            }
            return null;
        }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }
}
