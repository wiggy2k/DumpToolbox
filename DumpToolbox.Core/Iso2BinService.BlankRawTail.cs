namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    // A zero cooked suffix can represent completely silent raw frames. This
    // separate Mode 1 model is bounded to 512 terminal sectors outside the PVD's
    // declared volume. It never blanks a live volume sector or nonzero payload.
    private static async Task<bool> TryMatchBlankMode1RawTailAsync(string path, long sectors,
        HashTarget target, ImageCrc32Patches screen, IProgress<string>? activity, CancellationToken ct)
    {
        if (sectors < 19 || target.Size != sectors * 2352 ||
            target.NormalizedMd5 is null && target.NormalizedSha1 is null) return false;
        long volume;
        var patches = new List<ImageBytePatch>();
        using (var input = File.OpenRead(path))
        {
            input.Position = 16 * 2352; var descriptor = new byte[2352]; input.ReadExactly(descriptor);
            if (descriptor[15] != 1 || descriptor[16] != 1 || !descriptor.AsSpan(17, 5).SequenceEqual("CD001"u8)) return false;
            volume = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(96));
            if (volume <= 16 || volume >= sectors ||
                volume != System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(descriptor.AsSpan(100))) return false;
            for (long lba = sectors - 1; lba >= Math.Max(volume, sectors - 512); lba--)
            {
                ct.ThrowIfCancellationRequested(); var before = new byte[2352];
                input.Position = lba * 2352; input.ReadExactly(before);
                if (before[15] != 1 || before.AsSpan(16, 2048).IndexOfAnyExcept((byte)0) >= 0) break;
                patches.Add(new(lba * 2352, before, new byte[2352]));
            }
        }
        var selected = new List<ImageBytePatch>();
        foreach (var patch in patches)
        {
            ct.ThrowIfCancellationRequested(); selected.Add(patch);
            if (screen.Calculate(selected) != target.Crc32) continue;
            if (await AcceptMode1RawPatchesAsync(path, target, selected,
                $"{selected.Count} silent raw terminal frame(s) after declared volume", activity, ct)) return true;
        }
        return false;
    }

    // A target-verified raw framing hypothesis, not a mastering default. Some
    // data-track tails end in silent raw frames rather than framed CD sectors.
    internal static async Task<bool> TryMatchBlankRawTailAsync(string partial, int sectors, int blankTail,
        HashTarget target, IProgress<string>? activity, CancellationToken ct)
    {
        if (blankTail < 1 || sectors < 19 || target.Size != (long)sectors * 2352 ||
            target.NormalizedMd5 is null && target.NormalizedSha1 is null) return false;
        int window = Math.Min(Math.Min(blankTail, 512), sectors);
        var profiles = await ReadXaFilesystemProfilesAsync(partial, sectors, activity, ct);
        IEnumerable<(string Name, byte[]? Map)> policies = new[] { ("preserved XA", (byte[]?)null) }
            .Concat(profiles.Take(3).Select(p => (p.Name, (byte[]?)p.Submodes)));
        string baselinePath = partial + "." + Guid.NewGuid().ToString("N") + ".blank-raw-baseline";
        string candidate = baselinePath + ".candidate";
        try
        {
            foreach (var policy in policies)
            {
                string path = partial;
                if (policy.Map is not null)
                {
                    using var input = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
                    using var output = new FileStream(baselinePath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
                    byte[] frame = new byte[2352];
                    for (int lba = 0; lba < sectors; lba++)
                    {
                        if ((lba & 255) == 0) ct.ThrowIfCancellationRequested();
                        input.ReadExactly(frame);
                        if ((policy.Map[lba] & 0x20) != 0 && !IsBlankXaPayload(frame)) break;
                        output.Write(BuildXaCandidateSector(lba, frame.AsSpan(24, 2048), policy.Map[lba], (policy.Map[lba] & 0x20) != 0, true));
                    }
                    path = baselinePath;
                }
                if (new FileInfo(path).Length != target.Size) continue;
                var hashes = await ReadXaTargetHashesAsync(path, ct);
                var screen = new ImageCrc32Patches(target.Size, hashes.Crc);
                byte[][] originals = new byte[window][];
                using (var input = File.OpenRead(path))
                {
                    input.Position = (long)(sectors - window) * 2352;
                    for (int i = 0; i < window; i++)
                    {
                        originals[i] = new byte[2352]; input.ReadExactly(originals[i]);
                    }
                }
                for (int rawCount = 1; rawCount <= Math.Min(2, window); rawCount++)
                foreach (byte submode in new byte[] { 0x20, 0x28 })
                foreach (bool edc in new[] { true, false })
                {
                    var patches = new List<ImageBytePatch>();
                    bool eligible = true;
                    for (int i = window - rawCount; i < window; i++)
                    {
                        if (!IsBlankXaPayload(originals[i])) { eligible = false; break; }
                        patches.Add(new((long)(sectors - window + i) * 2352, originals[i], new byte[2352]));
                    }
                    if (!eligible) continue;
                    for (int form2Count = 0; form2Count <= window - rawCount; form2Count++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (form2Count > 0)
                        {
                            int i = window - rawCount - form2Count;
                            if (!IsBlankXaPayload(originals[i])) break;
                            int lba = sectors - window + i;
                            patches.Add(new((long)lba * 2352, originals[i], BuildXaCandidateSector(lba, new byte[2048], submode, true, edc)));
                        }
                        if (form2Count == 0 && (submode != 0x20 || !edc)) continue;
                        if (screen.Calculate(patches) != target.Crc32) continue;
                        File.Copy(path, candidate, true);
                        using (var output = File.OpenWrite(candidate))
                            foreach (var patch in patches) { output.Position = patch.Offset; output.Write(patch.Replacement); }
                        var candidateHashes = await ReadXaTargetHashesAsync(candidate, ct);
                        if (!MatchesXaTarget(candidateHashes, target)) continue;
                        ct.ThrowIfCancellationRequested(); File.Move(candidate, partial, true);
                        activity?.Report($"BLANK RAW TAIL TARGET MATCHED: {policy.Name}, {form2Count} blank Form 2 sector(s), XA {submode:X2}, EDC {edc}, {rawCount} silent raw terminal frame(s); every supplied target hash matches.");
                        return true;
                    }
                }
            }
            return false;
        }
        finally { DeleteQuietly(candidate); DeleteQuietly(baselinePath); }
    }
}
