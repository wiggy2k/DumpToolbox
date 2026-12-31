namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    private static async Task<bool> TryMatchMode1Fill55TargetAsync(string path, long sectors,
        HashTarget target, uint baselineCrc, IProgress<string>? activity, CancellationToken ct)
    {
        if (target.NormalizedMd5 is null && target.NormalizedSha1 is null) return false;
        var patches = new List<ImageBytePatch>();
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024))
        {
            byte[] frame = new byte[RawSectorSize];
            for (long lba = 0; lba < sectors; lba++)
            {
                if ((lba & 255) == 0) ct.ThrowIfCancellationRequested();
                input.ReadExactly(frame);
                if (frame[15] != 1) return false;
                if (frame.AsSpan(16, CookedSectorSize).IndexOfAnyExcept((byte)0x55) >= 0) continue;
                byte[] after = (byte[])frame.Clone(); after.AsSpan(16).Fill(0x55);
                if (!frame.AsSpan().SequenceEqual(after))
                    patches.Add(new(lba * RawSectorSize, (byte[])frame.Clone(), after));
                if (patches.Count > 4096) return false;
            }
        }
        if (patches.Count == 0 || new ImageCrc32Patches(sectors * RawSectorSize, baselineCrc).Calculate(patches) != target.Crc32)
            return false;
        activity?.Report($"Mode 1 CRC candidate: {patches.Count:N0} all-55 payload sector(s) with all 2336 body bytes filled with 55; checking every supplied target hash.");
        string candidate = path + "." + Guid.NewGuid().ToString("N") + ".fill55-candidate";
        try
        {
            await using (var source = OpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan, 1024 * 1024))
            await using (var output = OpenNewOutput(candidate, 1024 * 1024))
                await source.CopyToAsync(output, ct);
            await using (var output = new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                foreach (ImageBytePatch patch in patches)
                {
                    ct.ThrowIfCancellationRequested(); output.Position = patch.Offset;
                    await output.WriteAsync(patch.Replacement, ct);
                }
            if (!MatchesXaTarget(await ReadXaTargetHashesAsync(candidate, ct), target)) return false;
            ct.ThrowIfCancellationRequested(); File.Move(candidate, path, true);
            activity?.Report("Mode 1 all-55 sector-body profile matched every supplied target hash; original payloads and sector headers retained.");
            return true;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
