using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    // Keep the ordinary conversion on disk. CRC linearity screens candidates without
    // rewriting the image; only CRC hits need a full image and stronger hash checks.
    private static async Task TryMatchXaTargetAsync(string partial, long sectors, HashTarget target,
        IProgress<string>? activity, CancellationToken ct)
    {
        var baseline = await ReadXaTargetHashesAsync(partial, ct);
        if (MatchesXaTarget(baseline, target))
        {
            activity?.Report("Standard Mode 2 Form 1 conversion matches all supplied target hashes.");
            return;
        }
        if (await TryMatchXaAddressBiasAsync(partial, checked((int)sectors), target, activity, ct)) return;

        long blankTail = 0;
        byte[] sector = new byte[RawSectorSize];
        await using (var input = OpenRead(partial, FileOptions.Asynchronous | FileOptions.RandomAccess, RawSectorSize))
        {
            for (long lba = sectors - 1; lba >= 0; lba--)
            {
                ct.ThrowIfCancellationRequested();
                input.Position = lba * RawSectorSize;
                await ReadExactlyAsync(input, sector, ct);
                if (!IsBlankXaPayload(sector)) break;
                blankTail++;
            }
        }
        activity?.Report($"Target mismatch; searching XA submodes and 0–{blankTail:N0} blank Form 2 tail sectors.");

        var shift = Crc32.CreateShiftOperator(RawSectorSize).CreateByteTables();
        uint Shift(uint crc) => Crc32.ShiftOperator.ApplyByteTables(shift, crc);
        byte[] generic = BuildXaCandidateSector(0, new byte[CookedSectorSize], 0x08, false, true);
        uint Difference(byte[] a, byte[] b) => Crc32.Compute(a) ^ Crc32.Compute(b);
        string candidate = partial + ".xa-" + Guid.NewGuid().ToString("N");
        try
        {
            if (await SearchSubmodes(
                    [0x08, 0x00, 0x09, 0x89, 0x88, 0x01, 0x80, 0x81],
                    [0x20, 0x28, 0x60, 0x68, 0xa0, 0xa8, 0xe0, 0xe8])) return;

            foreach (var profile in await ReadXaFilesystemProfilesAsync(partial, (int)sectors, activity, ct, targeted: true))
            {
                activity?.Report($"Trying sector-specific XA profile: {profile.Name}.");
                uint[]? markerDeltas = profile.MarkerDirectories is null ? null : new uint[profile.Submodes.Length];
                byte[] modes = markerDeltas is null ? profile.Submodes.Distinct().ToArray() :
                    profile.Submodes.Append((byte)8).Append((byte)0x89).Distinct().ToArray();
                uint[] weights = new uint[256];
                foreach (byte mode in modes)
                    weights[mode] = Difference(generic, BuildXaCandidateSector(0, new byte[CookedSectorSize], mode, (mode & 0x20) != 0, true));
                uint profileDelta = 0;
                uint[] tailPrefix = new uint[(int)blankTail + 1];
                for (int i = profile.Submodes.Length - 1; i >= 0; i--)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    uint contribution = weights[profile.Submodes[i]];
                    profileDelta ^= contribution;
                    if (markerDeltas is not null) markerDeltas[i] = weights[8] ^ weights[0x89];
                    int length = profile.Submodes.Length - i;
                    if (length <= blankTail) tailPrefix[length] = tailPrefix[length - 1] ^ contribution;
                    foreach (byte mode in modes) weights[mode] = Shift(weights[mode]);
                }
                uint profileCrc = baseline.Crc ^ profileDelta;
                if (profile.MarkerDirectories is not null)
                {
                    foreach (var variant in DirectoryMarkerCandidates(profile, profileCrc, markerDeltas!, target.Crc32, ct))
                        if (await TryCandidate(0, 0, 0x20, true, target.Crc32, variant)) return;
                    continue;
                }
                if (profile.BridgeTail > 0)
                {
                    int tail = profile.BridgeTail;
                    if (blankTail < tail + 10) continue;
                    foreach (bool edc in new[] { true, false })
                    {
                        uint step = Difference(generic, BuildXaCandidateSector(0, new byte[CookedSectorSize], 0x20, true, edc));
                        uint delta = 0;
                        for (int i = 0; i < tail; i++) delta = Shift(delta) ^ step;
                        if (await TryCandidate(0, tail, 0x20, edc, profileCrc ^ tailPrefix[tail] ^ delta, profile)) return;
                    }
                    continue;
                }
                if (await TryCandidate(0, 0, 0x20, true, profileCrc, profile)) return;
                for (int sm = 0; sm < 256; sm++)
                {
                    if ((sm & 0x20) == 0) continue;
                    foreach (bool edc in new[] { true, false })
                    {
                        uint step = Difference(generic, BuildXaCandidateSector(0, new byte[CookedSectorSize], (byte)sm, true, edc));
                        uint delta = 0;
                        for (int length = 1; length <= blankTail; length++)
                        {
                            if ((length & 4095) == 0) ct.ThrowIfCancellationRequested();
                            delta = Shift(delta) ^ step;
                            if (await TryCandidate(0, length, (byte)sm, edc,
                                    profileCrc ^ delta ^ tailPrefix[length], profile)) return;
                        }
                    }
                }
            }

            if (await TryMatchBlankRawTailAsync(partial, checked((int)sectors), checked((int)blankTail), target, activity, ct)) return;
            activity?.Report("Common XA patterns did not match; last-resort search: all 128 Form 1 submode bytes, all 128 Form 2 submode bytes, every blank tail length, with and without Form 2 EDC.");
            byte[] allForm1 = Enumerable.Range(0, 256).Where(v => (v & 0x20) == 0).Select(v => (byte)v).ToArray();
            byte[] allForm2 = Enumerable.Range(0, 256).Where(v => (v & 0x20) != 0).Select(v => (byte)v).ToArray();
            if (await SearchSubmodes(allForm1, allForm2)) return;
            if (await SearchXaVariationsAsync(partial, checked((int)sectors), checked((int)blankTail), baseline.Crc, target, activity, ct)) return;
            activity?.Report("No XA submode / blank Form 2 tail candidate matched all supplied hashes; retaining the standard conversion.");
        }
        finally { DeleteQuietly(candidate); }

        async Task<bool> SearchSubmodes(byte[] form1Submodes, byte[] form2Submodes)
        {
            foreach (byte submode in form1Submodes)
            {
                ct.ThrowIfCancellationRequested();
                byte[] form1 = BuildXaCandidateSector(0, new byte[CookedSectorSize], submode, false, true);
                uint uniformDelta = 0;
                uint delta = Difference(generic, form1);
                for (long i = 0; i < sectors; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    uniformDelta = Shift(uniformDelta) ^ delta;
                }

                // Try a uniform Form 1 image before introducing a Form 2 tail.
                if (await TryCandidate(submode, 0, 0x20, true, baseline.Crc ^ uniformDelta)) return true;
                foreach (byte tailSubmode in form2Submodes)
                foreach (bool edc in new[] { true, false })
                {
                    uint tailDelta = 0;
                    uint tailSectorDelta = Difference(form1,
                        BuildXaCandidateSector(0, new byte[CookedSectorSize], tailSubmode, true, edc));
                    for (long length = 1; length <= blankTail; length++)
                    {
                        if ((length & 4095) == 0) ct.ThrowIfCancellationRequested();
                        tailDelta = Shift(tailDelta) ^ tailSectorDelta;
                        if (await TryCandidate(submode, length, tailSubmode, edc,
                                baseline.Crc ^ uniformDelta ^ tailDelta)) return true;
                    }
                }
            }
            return false;
        }

        async Task<bool> TryCandidate(byte submode, long tail, byte tailSubmode, bool edc, uint crc, XaSubmodeProfile? profile = null)
        {
            if (crc != target.Crc32) return false;
            ct.ThrowIfCancellationRequested();
            string description = profile?.Name ?? $"Form 1 submode {submode:X2}";
            activity?.Report($"XA CRC candidate: {description}; {tail:N0} blank Form 2 tail sector(s), submode {tailSubmode:X2}, EDC {(edc ? "present" : "absent")}. Checking all supplied hashes.");
            DeleteQuietly(candidate);
            await using (var input = OpenRead(partial, FileOptions.Asynchronous | FileOptions.SequentialScan, RawSectorSize * BatchSectors))
            await using (var output = OpenNewOutput(candidate, RawSectorSize * BatchSectors))
            {
                byte[] buffer = new byte[RawSectorSize * BatchSectors];
                for (long lba = 0; lba < sectors;)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(BatchSectors, sectors - lba);
                    await ReadExactlyAsync(input, buffer.AsMemory(0, count * RawSectorSize), ct);
                    RebuildXaCandidateBatch(buffer, count, lba, sectors - tail, submode, tailSubmode, edc, profile?.Submodes);
                    await output.WriteAsync(buffer.AsMemory(0, count * RawSectorSize), ct);
                    lba += count;
                }
            }
            var hashes = await ReadXaTargetHashesAsync(candidate, ct);
            if (!MatchesXaTarget(hashes, target))
            {
                activity?.Report("XA CRC candidate rejected: additional target hashes differ.");
                return false;
            }
            ct.ThrowIfCancellationRequested();
            File.Move(candidate, partial, overwrite: true);
            activity?.Report($"XA target matched all supplied hashes: {description}; final {tail:N0} sector(s) Form 2, submode {tailSubmode:X2}, EDC {(edc ? "present" : "absent")}.");
            return true;
        }
    }

    private static bool IsBlankXaPayload(byte[] sector) =>
        sector.AsSpan(24, CookedSectorSize).IndexOfAnyExcept((byte)0) < 0;

    internal static byte[] BuildXaCandidateSector(long lba, ReadOnlySpan<byte> payload, byte submode, bool form2, bool edc)
    {
        byte[] sector = new byte[RawSectorSize];
        CdRawSectorCodec.InitializeSector(sector, lba, 2);
        sector[18] = sector[22] = submode;
        if (form2)
        {
            if (payload.IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidOperationException("Only blank cooked sectors can be reconstructed as blank Form 2 sectors.");
            if (edc)
                BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(2348), CdRawSectorCodec.ComputeEdc(sector.AsSpan(16, 2332)));
        }
        else
        {
            payload.CopyTo(sector.AsSpan(24, CookedSectorSize));
            BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(2072), CdRawSectorCodec.ComputeEdc(sector.AsSpan(16, 2056)));
            CdRawSectorCodec.GenerateEcc(sector, zeroAddress: true);
        }
        return sector;
    }

    internal static void RebuildXaCandidateBatch(byte[] buffer, int count, long firstLba, long tailStart,
        byte submode, byte tailSubmode, bool edc, byte[]? submodes = null)
    {
        for (int i = 0; i < count; i++)
        {
            var sector = buffer.AsSpan(i * RawSectorSize, RawSectorSize);
            bool tail = firstLba + i >= tailStart;
            byte mode = tail ? tailSubmode : submodes?[(int)(firstLba + i)] ?? submode;
            BuildXaCandidateSector(firstLba + i, sector.Slice(24, CookedSectorSize),
                mode, (mode & 0x20) != 0, tail ? edc : true).CopyTo(sector);
        }
    }

    private static bool MatchesXaTarget((uint Crc, string Md5, string Sha1) hashes, HashTarget target) =>
        hashes.Crc == target.Crc32 &&
        (target.NormalizedMd5 is null || target.NormalizedMd5 == hashes.Md5) &&
        (target.NormalizedSha1 is null || target.NormalizedSha1 == hashes.Sha1);

    private static async Task<(uint Crc, string Md5, string Sha1)> ReadXaTargetHashesAsync(string path, CancellationToken ct)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        await using var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan, 1024 * 1024);
        byte[] buffer = new byte[1024 * 1024];
        uint crc = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            crc = Crc32.Compute(buffer.AsSpan(0, count), crc);
            md5.AppendData(buffer, 0, count);
            sha1.AppendData(buffer, 0, count);
        }
        return (crc, Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant());
    }
}
