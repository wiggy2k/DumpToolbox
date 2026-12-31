namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    // Recover only framing/body bytes absent from a cooked projection. These are
    // hypotheses until CRC32 and every supplied strong whole-image hash agree.
    private static async Task<bool> TryMatchMode1RawProfilesAsync(string path, long sectors,
        HashTarget target, uint baselineCrc, IProgress<string>? activity, CancellationToken ct)
    {
        if (target.Size != sectors * 2352 || target.NormalizedMd5 is null && target.NormalizedSha1 is null) return false;
        if (await new Mode1PageCounterTailRecoveryService().TryRecoverAsync(path, target, baselineCrc, activity, ct) is not null) return true;
        var screen = new ImageCrc32Patches(target.Size, baselineCrc);
        if (await TryMatchBlankMode1RawTailAsync(path, sectors, target, screen, activity, ct)) return true;
        if (await TryMatchMode1SparseMode2BoundaryAsync(path, sectors, target, screen, activity, ct)) return true;
        if (await TryMatchSparseBlankMode1FramesAsync(path, sectors, target, screen, activity, ct)) return true;
        if (await TryMatchMode1ZeroBodyIntervalAsync(path, sectors, target, baselineCrc, activity, ct)) return true;
        var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
        var runs = new List<(long Start, int Pattern, List<byte[]> Frames)>();
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024))
        {
            long start = 0; int lastPattern = -1; var frames = new List<byte[]>();
            void Flush()
            {
                // Ordinary zero runs are common file padding. The observed error
                // transfer is ten frames, sometimes adjacent to one canonical zero.
                if (lastPattern >= 0 && frames.Count is >= 2 and <= 64 &&
                    (lastPattern != 0 || frames.Count is 10 or 11))
                    runs.Add((start, lastPattern, frames));
                frames = new();
            }
            var frame = new byte[2352];
            for (long lba = 0; lba <= sectors; lba++)
            {
                ct.ThrowIfCancellationRequested();
                int pattern = -1;
                if (lba < sectors)
                {
                    input.ReadExactly(frame); if (frame[15] != 1) return false;
                    if (frame.AsSpan(16, 2048).IndexOfAnyExcept((byte)0) < 0) pattern = 0;
                    else if (frame.AsSpan(16, 2048).IndexOfAnyExcept((byte)0x55) < 0) pattern = 1;
                    else
                    {
                        bool filled = true;
                        for (int p = 16; p < 2064; p++) if (frame[p] != (byte)(mask[p] ^ 0x55)) { filled = false; break; }
                        if (filled) pattern = 2;
                    }
                }
                if (pattern != lastPattern) { Flush(); start = lba; lastPattern = pattern; }
                if (pattern >= 0 && frames.Count <= 64) frames.Add((byte[])frame.Clone());
                if (runs.Count > 128) break;
                // Count 65 means an oversized run; retain no further frames.
            }
        }
        // Bound both inference and memory; do not search arbitrary payloads.
        if (runs.Count <= 128)
        foreach (var run in runs.SelectMany(run => run.Frames.Count >= 3
            ? new[] { run, (Start: run.Start, Pattern: run.Pattern, Frames: run.Frames.Take(run.Frames.Count - 1).ToList()) }
            : new[] { run }))
        {
            List<ImageBytePatch> Patches(uint address)
            {
                var result = new List<ImageBytePatch>(run.Frames.Count);
                for (int i = 0; i < run.Frames.Count; i++)
                {
                    var before = run.Frames[i]; var after = (byte[])before.Clone();
                    after[12] = (byte)address; after[13] = (byte)(address >> 8); after[14] = (byte)(address >> 16);
                    for (int p = 16; p < 2352; p++) after[p] = run.Pattern switch { 0 => 0, 1 => 0x55, _ => (byte)(mask[p] ^ 0x55) };
                    result.Add(new((run.Start + i) * 2352, before, after));
                }
                return result;
            }
            uint zero = screen.Calculate(Patches(0));
            uint[] effects = Enumerable.Range(0, 24).Select(bit => screen.Calculate(Patches(1u << bit)) ^ zero).ToArray();
            foreach (uint address in SolveMode1ProfileBits(effects, target.Crc32 ^ zero))
                if (await AcceptMode1RawPatchesAsync(path, target, Patches(address),
                    $"repeated {run.Frames.Count}-sector filled-body run at LBA {run.Start}, pattern {run.Pattern}, shared MSF {address & 255:X2} {(address >> 8) & 255:X2} {(address >> 16) & 255:X2}", activity, ct)) return true;
        }

        // Upper Mode-byte block indicators are independent of the payload and
        // can occur in a short terminal region. Recompute complete Mode 1 EDC/ECC.
        var terminal = new List<(long Lba, byte[] Frame)>();
        using (var input = File.OpenRead(path))
        for (long lba = Math.Max(0, sectors - 4); lba < sectors; lba++)
        { var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame); terminal.Add((lba, frame)); }
        List<ImageBytePatch> Flags(uint bits)
        {
            var result = new List<ImageBytePatch>();
            for (int i = 0; i < terminal.Count; i++)
            {
                int flags = (int)((bits >> (i * 3)) & 7); if (flags == 0) continue;
                var (lba, before) = terminal[i]; var after = (byte[])before.Clone(); after[15] |= (byte)(flags << 5);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                result.Add(new(lba * 2352, before, after));
            }
            return result;
        }
        uint[] flagEffects = Enumerable.Range(0, terminal.Count * 3).Select(bit => screen.Calculate(Flags(1u << bit)) ^ baselineCrc).ToArray();
        foreach (uint bits in SolveMode1ProfileBits(flagEffects, target.Crc32 ^ baselineCrc))
            if (bits != 0 && await AcceptMode1RawPatchesAsync(path, target, Flags(bits), "terminal upper Mode-byte block indicators", activity, ct)) return true;
        return false;
    }

    // Cooked zero payloads cannot distinguish a framed sector from a completely
    // blank raw frame. Test only the system area and track/volume boundaries,
    // never arbitrary zero-filled file sectors. CRC selects a bounded subset;
    // complete target hashes remain mandatory before changing the image.
    private static async Task<bool> TryMatchSparseBlankMode1FramesAsync(string path, long sectors,
        HashTarget target, ImageCrc32Patches screen, IProgress<string>? activity, CancellationToken ct)
    {
        if (sectors < 19) return false;
        var positions = Enumerable.Range(0, 16).Select(i => (long)i).ToHashSet();
        using var input = File.OpenRead(path);
        input.Position = 16 * 2352; var descriptor = new byte[2352]; input.ReadExactly(descriptor);
        if (descriptor[15] != 1) return false;
        if (descriptor[16] == 1 && descriptor.AsSpan(17, 5).SequenceEqual("CD001"u8))
        {
            long volume = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(96));
            if (volume > 16 && volume <= sectors)
                foreach (long p in new[] { volume - 1, volume, volume + 150, volume + 151 }) positions.Add(p);
        }
        foreach (int delta in new[] { 1, 2, 4, 150, 151, 152 }) positions.Add(sectors - delta);
        var patches = new List<ImageBytePatch>();
        foreach (long lba in positions.Where(p => p >= 0 && p < sectors).Order())
        {
            ct.ThrowIfCancellationRequested(); input.Position = lba * 2352;
            var before = new byte[2352]; input.ReadExactly(before);
            if (before[15] != 1 || before.AsSpan(16, 2048).IndexOfAnyExcept((byte)0) >= 0) continue;
            patches.Add(new(lba * 2352, before, new byte[2352]));
        }
        input.Dispose();
        if (patches.Count is 0 or > 32) return false;
        uint baseline = screen.Calculate([]);
        var effects = patches.Select(p => screen.Calculate([p]) ^ baseline).ToArray();
        foreach (uint selection in SolveMode1ProfileBits(effects, baseline ^ Convert.ToUInt32(target.Crc32Hex, 16)))
        {
            if (selection == 0) continue;
            var chosen = patches.Where((p, i) => (selection & (1u << i)) != 0).ToArray();
            if (await AcceptMode1RawPatchesAsync(path, target, chosen,
                $"{chosen.Length} blank raw frame(s) in bounded system/volume/track boundary positions", activity, ct)) return true;
        }
        return false;
    }

    internal static uint[] SolveMode1ProfileBits(uint[] effects, uint difference)
    {
        if (effects.Length > 32) return [];
        var basis = new uint[32]; var masks = new uint[32]; var nulls = new List<uint>();
        for (int i = 0; i < effects.Length; i++)
        {
            uint v = effects[i], m = 1u << i;
            for (int bit = 31; bit >= 0; bit--)
            {
                if ((v & (1u << bit)) == 0) continue;
                if (basis[bit] != 0) { v ^= basis[bit]; m ^= masks[bit]; }
                else { basis[bit] = v; masks[bit] = m; break; }
            }
            if (v == 0) nulls.Add(m);
        }
        if (nulls.Count > 4) return [];
        uint solution = 0;
        for (int bit = 31; bit >= 0; bit--)
        {
            if ((difference & (1u << bit)) == 0) continue;
            if (basis[bit] == 0) return [];
            difference ^= basis[bit]; solution ^= masks[bit];
        }
        return Enumerable.Range(0, 1 << nulls.Count).Select(choice =>
        { uint value = solution; for (int i = 0; i < nulls.Count; i++) if ((choice & (1 << i)) != 0) value ^= nulls[i]; return value; }).ToArray();
    }

    private static async Task<bool> AcceptMode1RawPatchesAsync(string path, HashTarget target,
        IReadOnlyList<ImageBytePatch> patches, string description, IProgress<string>? activity, CancellationToken ct)
    {
        activity?.Report($"Mode 1 CRC candidate: {description}; checking every supplied target hash.");
        string candidate = path + "." + Guid.NewGuid().ToString("N") + ".raw-profile-candidate";
        try
        {
            await using (var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan, 1024 * 1024))
            await using (var output = OpenNewOutput(candidate, 1024 * 1024)) await input.CopyToAsync(output, ct);
            await using (var output = new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            foreach (var patch in patches) { ct.ThrowIfCancellationRequested(); output.Position = patch.Offset; await output.WriteAsync(patch.Replacement, ct); }
            if (!MatchesXaTarget(await ReadXaTargetHashesAsync(candidate, ct), target)) return false;
            ct.ThrowIfCancellationRequested(); File.Move(candidate, path, true);
            activity?.Report($"Mode 1 target matched every supplied hash: {description}."); return true;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
