using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    private sealed record XaRange(int Start, int Count, uint Header, bool Edc = true);

    // A finite search over mastering policies, not arbitrary independent headers
    // at every sector (that space is exponential). Every CRC hit is rebuilt and
    // checked against every supplied hash before replacing the ordinary output.
    private static async Task<bool> SearchXaVariationsAsync(string partial, int sectors, int blankTail,
        uint baselineCrc, HashTarget target, IProgress<string>? activity, CancellationToken ct)
    {
        var profiles = await ReadXaFilesystemProfilesAsync(partial, sectors, activity, ct, extended: true);
        var shift = Crc32.CreateShiftOperator(RawSectorSize).CreateByteTables();
        uint Shift(uint crc) => Crc32.ShiftOperator.ApplyByteTables(shift, crc);
        byte[] empty = new byte[CookedSectorSize];
        byte[] generic = BuildXaHeaderSector(0, empty, 0x00080000, true);
        uint Difference(uint header, bool edc = true) =>
            Crc32.Compute(generic) ^ Crc32.Compute(BuildXaHeaderSector(0, empty, header, edc));

        // Header byte changes also change EDC/ECC. Precompute the contribution
        // of each protected bit at each physical sector, including those fields.
        uint[][] influence = new uint[32][];
        for (int bit = 0; bit < 32; bit++)
        {
            if (bit == 21) continue; // Form 2 uses a different protection layout.
            influence[bit] = new uint[sectors];
            uint value = Difference(0x00080000u ^ (1u << bit));
            for (int i = sectors - 1; i >= 0; i--)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                influence[bit][i] = value;
                value = Shift(value);
            }
        }
        uint At(int lba, uint xor)
        {
            uint result = 0;
            while (xor != 0)
            {
                int bit = BitOperations.TrailingZeroCount(xor);
                result ^= influence[bit][lba];
                xor &= xor - 1;
            }
            return result;
        }
        // Form 2 changes the protection layout, not just an XA flag. These
        // profiles are emitted only for source sectors proved to be blank.
        var form2Influence = new Dictionary<byte, uint[]>();
        uint AtSubmode(int lba, byte submode)
        {
            if ((submode & 0x20) == 0) return At(lba, (uint)(submode ^ 8) << 16);
            if (!form2Influence.TryGetValue(submode, out var values))
            {
                values = new uint[sectors];
                uint value = Difference((uint)submode << 16);
                for (int i = sectors - 1; i >= 0; i--)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    values[i] = value; value = Shift(value);
                }
                form2Influence[submode] = values;
            }
            return values[lba];
        }

        var variants = new List<(uint Header, bool Edc)>();
        foreach (byte mode in new byte[] { 0, 8, 9, 0x88, 0x89 }) variants.Add(((uint)mode << 16, true));
        foreach (byte mode in new byte[] { 0x20, 0x28 })
        foreach (bool edc in new[] { true, false }) variants.Add(((uint)mode << 16, edc));
        var prefixes = variants.Select(v => Prefix(v.Header, v.Edc)).ToArray();
        uint[] Prefix(uint header, bool edc)
        {
            var values = new uint[blankTail + 1];
            uint step = Difference(header, edc), weight = step;
            for (int length = 1; length <= blankTail; length++)
            {
                values[length] = values[length - 1] ^ weight;
                weight = Shift(weight);
            }
            return values;
        }

        var singleTargets = new Dictionary<uint, List<int>>();
        string candidate = partial + ".xa-variation-" + Guid.NewGuid().ToString("N");
        long screened = 0;
        int index = 0, hashChecks = 0;
        var combinations = new XaTailCombinationSearch(partial, sectors, blankTail, target.Crc32,
            AtSubmode, At, Difference, Shift, Verify, activity, ct);
        try
        {
            activity?.Report("Last-resort filesystem search: cross-combining Roxio/Primo file, directory, path-table, descriptor, system and gap policies; Form 1/Form 2 tails and split post-volume layouts.");
            foreach (var profile in profiles)
            {
                ct.ThrowIfCancellationRequested();
                uint delta = 0;
                var undo = new uint[blankTail + 1];
                for (int i = sectors - 1; i >= 0; i--)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    uint part = AtSubmode(i, profile.Submodes[i]);
                    delta ^= part;
                    int length = sectors - i;
                    if (length <= blankTail) undo[length] = undo[length - 1] ^ part;
                }
                uint crc = baselineCrc ^ delta;
                uint wanted = crc ^ target.Crc32;
                if (!singleTargets.TryGetValue(wanted, out var indices)) singleTargets[wanted] = indices = [];
                indices.Add(index);
                screened++;
                if (crc == target.Crc32 && await Verify(profile, [], null)) return true;

                // Any uniform suffix: all 128 Form 1 bytes, all 128 Form 2
                // bytes, both Form 2 EDC policies, every blank suffix length.
                for (int mode = 0; mode < 256; mode++)
                foreach (bool edc in (mode & 32) == 0 ? new[] { true } : new[] { true, false })
                {
                    uint step = Difference((uint)mode << 16, edc), suffix = 0;
                    for (int length = 1; length <= blankTail; length++)
                    {
                        if ((length & 4095) == 0) ct.ThrowIfCancellationRequested();
                        suffix = Shift(suffix) ^ step;
                        screened++;
                        if ((crc ^ undo[length] ^ suffix) == target.Crc32 &&
                            await Verify(profile, [new(sectors - length, length, (uint)mode << 16, edc)], null)) return true;
                    }
                }

                foreach (int tail in GetXaTailLengths(sectors, profile.VolumeSectors, blankTail))
                {
                // Every split in the post-volume tail, in either order. This
                // includes Primo's one 08 sector then 151 zero-submode sectors.
                for (int left = 0; left < variants.Count; left++)
                for (int right = 0; right < variants.Count; right++)
                for (int split = 0; split <= tail; split++)
                {
                    ct.ThrowIfCancellationRequested();
                    int rightCount = tail - split;
                    uint replacement = prefixes[left][tail] ^ prefixes[left][rightCount] ^ prefixes[right][rightCount];
                    screened++;
                    if ((crc ^ undo[tail] ^ replacement) == target.Crc32 && await Verify(profile,
                        [new(sectors - tail, split, variants[left].Header, variants[left].Edc),
                         new(sectors - rightCount, rightCount, variants[right].Header, variants[right].Edc)], null)) return true;
                }
                // Independently vary the first and last tail sectors, with a
                // uniform middle, rather than assuming one contiguous suffix.
                if (tail >= 2)
                foreach (int lastCount in new[] { 1, 2 }.Where(n => n < tail))
                for (int left = 0; left < variants.Count; left++)
                for (int middle = 0; middle < variants.Count; middle++)
                for (int right = 0; right < variants.Count; right++)
                {
                    uint replacement = prefixes[left][tail] ^ prefixes[left][tail - 1] ^
                        prefixes[middle][tail - 1] ^ prefixes[middle][lastCount] ^ prefixes[right][lastCount];
                    screened++;
                    if ((crc ^ undo[tail] ^ replacement) == target.Crc32 && await Verify(profile,
                        [new(sectors - tail, 1, variants[left].Header, variants[left].Edc),
                         new(sectors - tail + 1, tail - 1 - lastCount, variants[middle].Header, variants[middle].Edc),
                         new(sectors - lastCount, lastCount, variants[right].Header, variants[right].Edc)], null)) return true;
                    // Mirror the short boundary runs: a one/two-sector island
                    // immediately before the final sector (e.g. F1/F2/F1).
                    int leading = tail - 1 - lastCount;
                    replacement = prefixes[left][tail] ^ prefixes[left][lastCount + 1] ^
                        prefixes[middle][lastCount + 1] ^ prefixes[middle][1] ^ prefixes[right][1];
                    screened++;
                    if ((crc ^ undo[tail] ^ replacement) == target.Crc32 && await Verify(profile,
                        [new(sectors - tail, leading, variants[left].Header, variants[left].Edc),
                         new(sectors - lastCount - 1, lastCount, variants[middle].Header, variants[middle].Edc),
                         new(sectors - 1, 1, variants[right].Header, variants[right].Edc)], null)) return true;
                }
                }
                if (await combinations.SearchProfileAsync(profile, crc)) return true;
                index++;
                if (index % 128 == 0) activity?.Report($"XA variations: {index:N0} distinct filesystem maps; {screened:N0} layouts screened.");
            }

            activity?.Report($"XA variations: {index:N0} filesystem maps; {screened:N0} layouts screened. Trying every single-sector XA byte change against these maps.");
            // Search all sectors, not just file boundaries. CRC lookup compares
            // each edit with every profile in one pass instead of rescanning
            // the image once per profile. The Form 1/Form 2 switch is handled
            // above, where blank payload safety can be established.
            uint[] values = new uint[256];
            for (int lba = 0; lba < sectors; lba++)
            {
                if ((lba & 255) == 0) ct.ThrowIfCancellationRequested();
                for (int field = 0; field < 4; field++)
                for (int value = 1; value < 256; value++)
                {
                    if (field == 2 && (value & 32) != 0) continue;
                    int bit = BitOperations.TrailingZeroCount((uint)value);
                    values[value] = values[value & (value - 1)] ^ influence[field * 8 + bit][lba];
                    if (!singleTargets.TryGetValue(values[value], out var matches)) continue;
                    foreach (int match in matches)
                    {
                        var profile = profiles.ElementAt(match);
                        // The bit influences above describe Form 1 protection.
                        // A field edit in a Form 2 base sector needs a different
                        // influence model and is deliberately not guessed here.
                        if ((profile.Submodes[lba] & 0x20) != 0) continue;
                        if (await Verify(profile, [], (lba, (uint)value << (field * 8)))) return true;
                    }
                }
            }
            if (await IndependentFlags()) return true;
            if (await combinations.SearchAllByteJointsAsync(profiles, baselineCrc)) return true;
            activity?.Report($"XA variation search exhausted its finite profile/tail/single-sector space; {hashChecks:N0} CRC survivors checked against all supplied hashes.");
            return false;
        }
        finally { DeleteQuietly(candidate); }

        async Task<bool> IndependentFlags()
        {
            // Enumerate the CRC solution space rather than assuming that every
            // file or metadata record uses the same EOF/EOR flags. Large trees
            // have exponentially many possibilities and are explicitly skipped.
            foreach (var profile in profiles.Take(3))
            foreach (bool fullMetadata in profile.Name.StartsWith("PrimoSDK", StringComparison.Ordinal) ? new[] { false, true } : new[] { false })
            {
                var variables = new List<(int Lba, uint Xor, uint Crc)>();
                foreach (int lba in profile.FileEnds ?? [])
                foreach (int bit in new[] { 16, 23 }) variables.Add((lba, 1u << bit, influence[bit][lba]));
                foreach (int lba in profile.RecordEnds ?? [])
                foreach (int bit in fullMetadata ? new[] { 16, 23 } : new[] { 16 }) variables.Add((lba, 1u << bit, influence[bit][lba]));
                int limit = fullMetadata ? 36 : 26;
                if (variables.Count == 0 || variables.Count > limit)
                {
                    activity?.Report($"Skipping independent XA flags for {profile.Name}: {variables.Count} bits exceeds the {limit}-bit finite-search limit.");
                    continue;
                }
                var basis = new uint[32];
                var representations = new ulong[32];
                var nulls = new List<ulong>();
                for (int j = 0; j < variables.Count; j++)
                {
                    uint c = variables[j].Crc;
                    ulong mask = 1ul << j;
                    for (int bit = 31; bit >= 0; bit--)
                    {
                        if ((c & (1u << bit)) == 0) continue;
                        if (basis[bit] == 0) { basis[bit] = c; representations[bit] = mask; break; }
                        c ^= basis[bit]; mask ^= representations[bit];
                    }
                    if (c == 0) nulls.Add(mask);
                }
                if (nulls.Count > 4)
                {
                    activity?.Report($"Skipping independent XA flags: {nulls.Count} unconstrained CRC bits exceeds the 4-bit survivor limit.");
                    continue;
                }
                uint crc = baselineCrc;
                var undo = new uint[blankTail + 1];
                for (int i = sectors - 1; i >= 0; i--)
                {
                    uint d = AtSubmode(i, profile.Submodes[i]);
                    crc ^= d;
                    if (sectors - i <= blankTail) undo[sectors - i] = undo[sectors - i - 1] ^ d;
                }
                int tail = profile.VolumeSectors > 0 && profile.VolumeSectors <= sectors && sectors - profile.VolumeSectors <= blankTail
                    ? sectors - profile.VolumeSectors : blankTail;
                // Do not let an overlay replace sectors whose flags are being
                // solved: XOR composition assumes disjoint edits and tail.
                if (variables.Any(v => v.Lba >= sectors - tail)) continue;
                activity?.Report($"Trying independent sector-specific XA flags: {variables.Count} EOF/EOR bits, {nulls.Count} free bits after CRC; {profile.Name}; {(fullMetadata ? "canonical tails" : "every common tail split")}.");
                byte[]? memoryTemplate = null;
                bool checkedPrediction = false;
                if (await Solve(crc ^ target.Crc32, [])) return true;
                for (int left = 0; left < variants.Count; left++)
                for (int right = 0; right < variants.Count; right++)
                for (int split = 0; split <= tail; split++)
                {
                    if (fullMetadata && left != right &&
                        !((split == 1 && ((left == 0 && right == 1) || (left == 1 && right == 0))) ||
                          (split == tail - 2 && left <= 1 && right >= 5))) continue;
                    if (left == right && split != 0) continue;
                    int count = tail - split;
                    uint replacement = prefixes[left][tail] ^ prefixes[left][count] ^ prefixes[right][count];
                    if (await Solve(crc ^ undo[tail] ^ replacement ^ target.Crc32,
                        [new(sectors - tail, split, variants[left].Header, variants[left].Edc),
                         new(sectors - count, count, variants[right].Header, variants[right].Edc)])) return true;
                }

                async Task<bool> Solve(uint wanted, XaRange[] ranges)
                {
                    ct.ThrowIfCancellationRequested();
                    ulong solution = 0;
                    for (int bit = 31; bit >= 0; bit--)
                    {
                        if ((wanted & (1u << bit)) == 0) continue;
                        if (basis[bit] == 0) return false;
                        wanted ^= basis[bit]; solution ^= representations[bit];
                    }
                    for (int k = 0; k < (1 << nulls.Count); k++)
                    {
                        ulong mask = solution;
                        for (int b = 0; b < nulls.Count; b++) if ((k & (1 << b)) != 0) mask ^= nulls[b];
                        var edits = new Dictionary<int, uint>();
                        for (int j = 0; j < variables.Count; j++)
                            if ((mask & (1ul << j)) != 0)
                                edits[variables[j].Lba] = edits.GetValueOrDefault(variables[j].Lba) ^ variables[j].Xor;
                        if ((long)sectors * RawSectorSize > 256L * 1024 * 1024)
                        {
                            if (await Verify(profile, ranges, null, edits)) return true;
                            continue;
                        }
                        // Reuse a rebuilt baseline for the many CRC solutions.
                        // Only the changed sectors need fresh EDC/ECC. A strong
                        // hash rejects false CRC hits before writing the image.
                        if (memoryTemplate is null)
                        {
                            memoryTemplate = await File.ReadAllBytesAsync(partial, ct);
                            RebuildVariationBatch(memoryTemplate, sectors, 0, profile.Submodes, [], null, null);
                        }
                        byte[] memory = (byte[])memoryTemplate.Clone();
                        var sites = new HashSet<int>(edits.Keys);
                        foreach (var range in ranges)
                            for (int i = range.Start; i < range.Start + range.Count; i++) sites.Add(i);
                        foreach (int lba in sites)
                        {
                            uint header = (uint)profile.Submodes[lba] << 16;
                            bool edc = true;
                            foreach (var range in ranges)
                                if (lba >= range.Start && lba - range.Start < range.Count) { header = range.Header; edc = range.Edc; }
                            header ^= edits.GetValueOrDefault(lba);
                            BuildXaHeaderSector(lba, memoryTemplate.AsSpan(lba * RawSectorSize + 24, CookedSectorSize), header, edc)
                                .CopyTo(memory, lba * RawSectorSize);
                        }
                        if (!checkedPrediction)
                        {
                            if (Crc32.Compute(memory) != target.Crc32) throw new InvalidDataException("Independent XA flags CRC prediction disagrees with rebuilt sectors.");
                            checkedPrediction = true;
                        }
                        hashChecks++;
                        if (hashChecks % 25 == 0) activity?.Report($"Independent XA flags: {hashChecks:N0} CRC survivors checked against strong hashes.");
                        if (target.NormalizedMd5 is { } md5 && Convert.ToHexString(MD5.HashData(memory)).ToLowerInvariant() != md5) continue;
                        if (target.NormalizedSha1 is { } sha1 && Convert.ToHexString(SHA1.HashData(memory)).ToLowerInvariant() != sha1) continue;
                        if (await Verify(profile, ranges, null, edits)) return true;
                    }
                    return false;
                }
            }
            return false;
        }

        async Task<bool> Verify(XaSubmodeProfile profile, XaRange[] ranges, (int Lba, uint Xor)? edit,
            Dictionary<int, uint>? edits = null)
        {
            ct.ThrowIfCancellationRequested();
            hashChecks++;
            string details = string.Join("; ", ranges.Where(r => r.Count > 0).Select(r => $"LBA {r.Start}+{r.Count}: {r.Header:X8}, EDC {r.Edc}"));
            if (edit is { } e) details += $"; LBA {e.Lba} XA XOR {e.Xor:X8}";
            if (edits is not null) details += "; independent sector flags: " + string.Join(", ", edits.OrderBy(e => e.Key).Take(64).Select(e => $"{e.Key}/XOR {e.Value:X8}")) +
                (edits.Count > 64 ? $"; {edits.Count:N0} edited sectors in total" : "");
            activity?.Report($"XA variation CRC candidate: {profile.Name}; {details}. Checking all supplied hashes.");
            DeleteQuietly(candidate);
            await using (var input = OpenRead(partial, FileOptions.Asynchronous | FileOptions.SequentialScan, RawSectorSize * BatchSectors))
            await using (var output = OpenNewOutput(candidate, RawSectorSize * BatchSectors))
            {
                byte[] buffer = new byte[RawSectorSize * BatchSectors];
                for (int first = 0; first < sectors;)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = Math.Min(BatchSectors, sectors - first);
                    await ReadExactlyAsync(input, buffer.AsMemory(0, count * RawSectorSize), ct);
                    RebuildVariationBatch(buffer, count, first, profile.Submodes, ranges, edit, edits);
                    await output.WriteAsync(buffer.AsMemory(0, count * RawSectorSize), ct);
                    first += count;
                }
            }
            var hashes = await ReadXaTargetHashesAsync(candidate, ct);
            if (hashes.Crc != target.Crc32) throw new InvalidDataException("XA variation CRC prediction disagrees with rebuilt sectors.");
            if (!MatchesXaTarget(hashes, target))
            {
                activity?.Report("XA variation CRC candidate rejected: additional target hashes differ.");
                return false;
            }
            ct.ThrowIfCancellationRequested();
            File.Move(candidate, partial, overwrite: true);
            activity?.Report($"XA target matched all supplied hashes: {profile.Name}; {details}.");
            return true;
        }
    }

    internal static IReadOnlyList<int> GetXaTailLengths(int sectors, int volumeSectors, int blankTail)
    {
        blankTail = Math.Clamp(blankTail, 0, sectors);
        int postVolume = volumeSectors > 0 && volumeSectors <= sectors ? sectors - volumeSectors : blankTail;
        return postVolume > 0 && postVolume < blankTail ? [postVolume, blankTail] : [blankTail];
    }

    private static void RebuildVariationBatch(byte[] buffer, int count, int first, byte[] submodes,
        XaRange[] ranges, (int Lba, uint Xor)? edit, Dictionary<int, uint>? edits)
    {
        for (int i = 0; i < count; i++)
        {
            int lba = first + i;
            uint header = (uint)submodes[lba] << 16;
            bool edc = true;
            foreach (var range in ranges)
                if (lba >= range.Start && lba - range.Start < range.Count) { header = range.Header; edc = range.Edc; }
            if (edit is { } e && e.Lba == lba) header ^= e.Xor;
            if (edits is not null && edits.TryGetValue(lba, out uint flags)) header ^= flags;
            var sector = buffer.AsSpan(i * RawSectorSize, RawSectorSize);
            BuildXaHeaderSector(lba, sector.Slice(24, CookedSectorSize), header, edc).CopyTo(sector);
        }
    }

    private static byte[] BuildXaHeaderSector(long lba, ReadOnlySpan<byte> payload, uint header, bool edc)
    {
        byte mode = (byte)(header >> 16);
        byte[] sector = new byte[RawSectorSize];
        CdRawSectorCodec.InitializeSector(sector, lba, 2);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(16), header);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(20), header);
        if ((mode & 32) == 0)
        {
            payload.CopyTo(sector.AsSpan(24, CookedSectorSize));
            BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(2072), CdRawSectorCodec.ComputeEdc(sector.AsSpan(16, 2056)));
            CdRawSectorCodec.GenerateEcc(sector, zeroAddress: true);
        }
        else
        {
            if (payload.IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidOperationException("Only blank cooked sectors can be reconstructed as blank Form 2 sectors.");
            if (edc) BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(2348), CdRawSectorCodec.ComputeEdc(sector.AsSpan(16, 2332)));
        }
        return sector;
    }
}
