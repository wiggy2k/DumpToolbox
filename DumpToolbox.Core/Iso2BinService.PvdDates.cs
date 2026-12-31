using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    private async Task<Iso2BinTargetVerification?> TryRawPvdDatesAsync(string baseline, HashTarget target,
        bool allowProfiles, bool allowLengthChange, IProgress<string>? activity, CancellationToken token,
        string? verifiedDestination = null)
    {
        if (target.PvdDates?.Snapshot() is not { Count: > 0 } fields ||
            target.NormalizedMd5 is null && target.NormalizedSha1 is null) return null;
        long bytes = new FileInfo(baseline).Length;
        if (bytes % RawSectorSize != 0 || !allowLengthChange && bytes != target.Size) return null;

        var descriptors = new List<(long Lba, byte[] Raw, int User)>();
        await using (var input = OpenRead(baseline, FileOptions.Asynchronous | FileOptions.RandomAccess, 65536))
        {
            for (long lba = 16; lba < Math.Min(64, bytes / RawSectorSize); lba++)
            {
                var raw = new byte[RawSectorSize]; input.Position = lba * RawSectorSize;
                await ReadExactlyAsync(input, raw, token);
                int logical = raw[15] & 3, user = logical == 1 ? 16 : logical == 2 ? 24 : -1;
                if (user < 0 || !raw.AsSpan(user + 1, 5).SequenceEqual(Cd001) || raw[user + 6] != 1) break;
                if (logical == 2 && (raw[18] & 32) != 0) return null;
                if (raw[user] == 255) break;
                if (raw[user] is 1 or 2) descriptors.Add((lba, raw, user));
            }
        }
        var primaries = descriptors.Where(d => d.Raw[d.User] == 1).ToArray();
        if (primaries.Length != 1) return null;
        var primary = primaries[0];
        if (!fields.Any(f => !primary.Raw.AsSpan(primary.User + f.Key, 17).SequenceEqual(f.Value))) return null;

        ImageBytePatch Change((long Lba, byte[] Raw, int User) d, bool mirrorOnly)
        {
            byte[] changed = d.Raw.ToArray();
            foreach (var f in fields)
                if (!mirrorOnly || d.Raw.AsSpan(d.User + f.Key, 17).SequenceEqual(primary.Raw.AsSpan(primary.User + f.Key, 17)))
                    f.Value.CopyTo(changed, d.User + f.Key);
            if (changed.AsSpan().SequenceEqual(d.Raw)) return new(d.Lba * RawSectorSize, d.Raw, changed);
            // Keep the original framing and any existing EDC/ECC fault delta.
            // Only the published metadata bytes and their derived fields change.
            byte[] canonical = d.Raw.ToArray();
            Recompute(canonical);
            Recompute(changed);
            int edc = (d.Raw[15] & 3) == 1 ? 2064 : 2072;
            for (int n = edc; n < edc + 4; n++) changed[n] ^= (byte)(d.Raw[n] ^ canonical[n]);
            for (int n = 2076; n < RawSectorSize; n++) changed[n] ^= (byte)(d.Raw[n] ^ canonical[n]);
            return new(d.Lba * RawSectorSize, d.Raw, changed);
        }
        static void Recompute(byte[] raw)
        {
            bool mode1 = (raw[15] & 3) == 1;
            int at = mode1 ? 2064 : 2072;
            uint edc = CdRawSectorCodec.ComputeEdc(mode1 ? raw.AsSpan(0, 2064) : raw.AsSpan(16, 2056));
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at), edc);
            CdRawSectorCodec.GenerateEcc(raw, !mode1);
        }

        var pvd = Change(primary, false);
        var mirrored = descriptors.Where(d => d.Raw[d.User] == 2).Select(d => Change(d, true))
            .Where(p => !p.Original.AsSpan().SequenceEqual(p.Replacement)).ToArray();
        // A pre-existing mirror relationship selects the combined candidate
        // first. The PVD-only candidate remains a fallback, not an assumption.
        var recipes = mirrored.Length > 0
            ? new[] { new[] { pvd }.Concat(mirrored).ToArray(), new[] { pvd } }
            : new[] { new[] { pvd } };
        string candidate = verifiedDestination is null ? baseline + ".pvd-dates-" + Guid.NewGuid().ToString("N")
            : verifiedDestination + ".candidate-" + Guid.NewGuid().ToString("N");
        var withoutDates = target with { PvdDates = null };
        try
        {
            foreach (var patches in recipes)
            {
                token.ThrowIfCancellationRequested(); File.Copy(baseline, candidate, true);
                await using (var output = new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None, 65536, true))
                    foreach (var patch in patches)
                    {
                        output.Position = patch.Offset;
                        await output.WriteAsync(patch.Replacement, token);
                    }
                activity?.Report($"PVD DATE: Testing published date bytes in the primary descriptor{(patches.Length > 1 ? " and originally mirrored supplementary fields" : "")}; existing framing and every supplied target hash are retained.");
                var result = await RepairRawTrackAsync(candidate, withoutDates, activity, token, allowProfiles, allowLengthChange);
                if (!result.Matched) continue;
                token.ThrowIfCancellationRequested(); File.Move(candidate, verifiedDestination ?? baseline, true);
                activity?.Report("PVD DATE: Published metadata recovery matched size and every supplied target hash.");
                return result;
            }
            return null;
        }
        finally { DeleteQuietly(candidate); }
    }

    internal async Task<HashCalculationResult?> TryPvdDateSourceAsync(string source, string cacheRoot,
        HashTarget target, IProgress<string>? activity, CancellationToken token)
    {
        if (target.PvdDates is null) return null;
        Directory.CreateDirectory(cacheRoot);
        string output = Path.Combine(cacheRoot, "pvd-verified-" + Guid.NewGuid().ToString("N") + ".bin");
        ValidateDifferentPaths(source, output);
        var result = await TryRawPvdDatesAsync(source, target, false, true, activity, token, output);
        return result is null ? null : new(output, result.Bytes, new Dictionary<string, string>
        { ["CRC32"] = result.Crc32, ["MD5"] = result.Md5, ["SHA-1"] = result.Sha1 });
    }
}
