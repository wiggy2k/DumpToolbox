using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Recovers an address-projected, PRNG-backed hidden protection allocation.
/// This needs the source image's hidden payload; ordinary extracted files are insufficient.</summary>
public sealed class DicPrngSignatureRecoveryService
{
    private const uint Multiplier = 214013, Increment = 2531011;
    private sealed record Allocation(long Start, long Bytes);

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.BaseLba != 0 || inspection.SectorSize != 2352 || inspection.SectorCount < 64 ||
            inspection.SectorCount > long.MaxValue / 2352 ||
            inspection.DicUnresolvedEccEdcMismatchLbas is not { Count: 12 } errors ||
            inspection.DicRawHeaderOverrides is not { } headers ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            new FileInfo(imagePath).Length != inspection.SectorCount * 2352) return null;

        var shifted = headers.Where(p => Mode1Header(p.Value) && HeaderLba(p.Value) == p.Key + 1).Select(p => p.Key).Order().ToArray();
        var zeroHeader = errors.Where(l => headers.TryGetValue(l, out var h) && Mode1Header(h) && h.AsSpan(0, 3).IndexOfAnyExcept((byte)0) < 0).Order().ToArray();
        if (!FourConsecutive(shifted) || !FourConsecutive(zeroHeader)) return null;
        if (errors.Any(l => headers.TryGetValue(l, out var h) && !Mode1Header(h))) return null;
        using var input = File.OpenRead(imagePath);
        byte[] Read(long lba)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var b = new byte[2352]; input.Position = checked(lba * 2352); input.ReadExactly(b); return b;
        }
        var allocations = FindAllocations(Read, inspection.SectorCount, cancellationToken);
        foreach (var allocation in allocations)
        {
            long end = allocation.Start + (allocation.Bytes + 2047) / 2048;
            if (errors.Any(l => l < allocation.Start || l >= end) || shifted.Any(l => l < allocation.Start || l + 1 >= end)) continue;
            int count = checked((int)(end - allocation.Start));
            var originals = Enumerable.Range(0, count).Select(n => Read(allocation.Start + n)).ToArray();
            if (originals.Any(b => b[15] != 1)) continue;
            var zeroPayload = errors.Except(zeroHeader).Where(l => originals[l - allocation.Start].AsSpan(16, 2048).IndexOfAnyExcept((byte)0) < 0).Order().ToArray();
            var edcOnly = errors.Except(zeroHeader).Except(zeroPayload).Order().ToArray();
            if (!FourConsecutive(zeroPayload) || !FourConsecutive(edcOnly) ||
                shifted[^1] >= zeroHeader[0] || zeroHeader[^1] >= zeroPayload[0] || zeroPayload[^1] >= edcOnly[0]) continue;

            byte[]? generated = null;
            // The first pages and final partial page may contain protection tables.
            // Infer a unique state from an intact page, then validate independent pages.
            for (int anchor = 2; anchor < Math.Min(count - 1, 16); anchor++)
            {
                if (errors.Contains(allocation.Start + anchor) || shifted.Contains(allocation.Start + anchor)) continue;
                if (!TryState(originals[anchor].AsSpan(16, 2048), out uint state, cancellationToken)) continue;
                uint inverse = 1;
                for (int n = 0; n < 5; n++) inverse = unchecked(inverse * (2 - Multiplier * inverse));
                for (int n = 0; n < anchor * 2048 + 5; n++) state = unchecked((state - Increment) * inverse);
                var proposed = new byte[count * 2048];
                for (int n = 0; n < proposed.Length; n++) { state = unchecked(state * Multiplier + Increment); proposed[n] = (byte)(state >> 16); }
                int validated = 0;
                for (int n = 2; n < count - 1; n++)
                    if (!errors.Contains(allocation.Start + n) && !shifted.Contains(allocation.Start + n) &&
                        originals[n].AsSpan(16, 2048).SequenceEqual(proposed.AsSpan(n * 2048, 2048))) validated++;
                if (validated >= 32) { generated = proposed; break; }
            }
            if (generated is null) continue;
            var replacements = originals.Select(b => b.ToArray()).ToArray();
            ReadOnlySpan<byte> Predicted(long lba) => generated.AsSpan(checked((int)(lba - allocation.Start)) * 2048, 2048);
            bool valid = true;
            foreach (long lba in shifted)
            {
                var donor = originals[lba + 1 - allocation.Start];
                if (donor.AsSpan(16, 4).IndexOfAnyExcept((byte)0) >= 0 || !donor.AsSpan(20, 2044).SequenceEqual(Predicted(lba)[4..])) { valid = false; break; }
                donor.AsSpan(16, 2048).CopyTo(replacements[lba - allocation.Start].AsSpan(16, 2048));
            }
            if (!valid) continue;
            long overwritten = shifted[^1] + 1;
            if (errors.Contains(overwritten) || originals[overwritten - allocation.Start].AsSpan(16, 2048)
                .SequenceEqual(Predicted(overwritten))) continue;
            Predicted(overwritten).CopyTo(replacements[overwritten - allocation.Start].AsSpan(16, 2048));
            foreach (long lba in zeroPayload)
            {
                var frame = replacements[lba - allocation.Start];
                Predicted(lba).CopyTo(frame.AsSpan(16, 2048)); frame.AsSpan(16, 4).Clear();
            }
            // Every intact page must agree. Only proven control pages, signature markers,
            // projected pages and the partial final page are allowed exceptions.
            for (int n = 2; n < count - 1 && valid; n++)
            {
                long lba = allocation.Start + n;
                var payload = replacements[n];
                if (errors.Contains(lba) || shifted.Contains(lba))
                    valid = payload.AsSpan(16, 4).IndexOfAnyExcept((byte)0) < 0 && payload.AsSpan(20, 2044).SequenceEqual(Predicted(lba)[4..]);
                else valid = payload.AsSpan(16, 2048).SequenceEqual(Predicted(lba));
            }
            if (!valid) continue;
            var patches = new List<ImageBytePatch>();
            var changed = shifted.Concat([overwritten]).Concat(errors).ToHashSet();
            if (changed.Any(l => inspection.DicExactZeroSectorLbas?.Contains(l) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(l) == true || inspection.DicLoggedFill55ExceptHeaderLbas?.Contains(l) == true)) continue;
            foreach (long lba in changed.Order())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var b = replacements[lba - allocation.Start];
                SkeletonResurrectionService.ApplyDicLoggedFramingOverrides(inspection, lba, b);
                if (zeroHeader.Contains(lba)) SetAddress(b, lba);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(b);
                if (zeroHeader.Contains(lba)) b.AsSpan(12, 3).Clear();
                else if (zeroPayload.Contains(lba)) b.AsSpan(2064).Clear();
                else if (edcOnly.Contains(lba)) b.AsSpan(2064, 4).Clear();
                if (inspection.DicExactRawSectorOverrides?.TryGetValue(lba, out var exact) == true && !b.AsSpan().SequenceEqual(exact)) { valid = false; break; }
                patches.Add(new(lba * 2352, originals[lba - allocation.Start], b));
            }
            if (!valid) continue;
            // Partial native captures are constraints too, never merely donor suggestions.
            var evidence = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
            foreach (long lba in changed)
                if (evidence.TryGetValue(lba, out var capture))
                    for (int n = 0; n < 2048; n++)
                        if (capture.Known[n] && capture.Data[n] != replacements[lba - allocation.Start][16 + n]) valid = false;
            if (!valid) continue;
            progress?.Report($"DIC SIGNATURE: Validated PRNG allocation at LBA {allocation.Start}; testing logged address projection, lost payloads and protection recipes.");
            baselineHashes ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: cancellationToken);
            var screen = new ImageCrc32Patches(input.Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
            if (screen.Calculate(patches) != expected) continue;
            string candidate = imagePath + $".{Guid.NewGuid():N}.prng-signature";
            try
            {
                await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                    new(new(true, 0, 0, 0, "logged PRNG signature recovery", []), patches), cancellationToken: cancellationToken);
                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) || hashes.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
                if (hashes.FileLength != inspection.SectorCount * 2352 || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                    !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                cancellationToken.ThrowIfCancellationRequested(); input.Dispose(); File.Move(candidate, imagePath, true);
                progress?.Report("DIC SIGNATURE MATCHED: Recovered projected and PRNG-backed signature payloads; size and every supplied target hash match.");
                return hashes with { FilePath = imagePath };
            }
            finally { if (File.Exists(candidate)) File.Delete(candidate); }
        }
        return null;
    }

    private static bool FourConsecutive(long[] values) => values.Length == 4 && values[^1] - values[0] == 3;
    private static bool Mode1Header(byte[] h) => h.Length == 3 || h.Length == 4 && h[3] == 1;
    internal static bool HasLoggedAddressPattern(SkeletonInspectionResult inspection)
    {
        if (inspection.DicUnresolvedEccEdcMismatchLbas is not { Count: 12 } errors || inspection.DicRawHeaderOverrides is not { } headers) return false;
        var shifted = headers.Where(p => Mode1Header(p.Value) && HeaderLba(p.Value) == p.Key + 1).Select(p => p.Key).Order().ToArray();
        var zero = errors.Where(l => headers.TryGetValue(l, out var h) && Mode1Header(h) && h.AsSpan(0, 3).IndexOfAnyExcept((byte)0) < 0).Order().ToArray();
        return FourConsecutive(shifted) && FourConsecutive(zero) && !errors.Any(l => headers.TryGetValue(l, out var h) && !Mode1Header(h));
    }
    private static long HeaderLba(byte[] header)
    {
        if (header.Length is not (3 or 4)) return long.MinValue;
        int Bcd(byte b) => (b & 15) <= 9 && (b >> 4) <= 9 ? (b >> 4) * 10 + (b & 15) : -1;
        int m = Bcd(header[0]), s = Bcd(header[1]), f = Bcd(header[2]);
        return m >= 0 && s is >= 0 and < 60 && f is >= 0 and < 75 ? m * 4500L + s * 75 + f - 150 : long.MinValue;
    }
    private static void SetAddress(byte[] frame, long lba)
    {
        long absolute = lba + 150;
        byte Bcd(long n) => (byte)(n / 10 * 16 + n % 10);
        frame[12] = Bcd(absolute / 4500); frame[13] = Bcd(absolute / 75 % 60); frame[14] = Bcd(absolute % 75);
    }
    private static bool TryState(ReadOnlySpan<byte> payload, out uint state, CancellationToken token)
    {
        state = 0; int hits = 0;
        for (uint low = 0; low < 65536; low++)
        {
            if ((low & 4095) == 0) token.ThrowIfCancellationRequested();
            uint first = ((uint)payload[4] << 16) | low, current = first; bool match = true;
            for (int n = 5; n < payload.Length; n++)
            {
                current = unchecked(current * Multiplier + Increment);
                if ((byte)(current >> 16) != payload[n]) { match = false; break; }
            }
            if (match) { state = first; if (++hits > 1) return false; }
        }
        return hits == 1;
    }
    private static List<Allocation> FindAllocations(Func<long, byte[]> read, long sectors, CancellationToken token)
    {
        uint Le(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        bool Both(byte[] b, int at) => Le(b, at) == BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at + 4));
        var pvd = read(16); var found = new List<Allocation>();
        if (pvd[15] != 1 || pvd[16] != 1 || !pvd.AsSpan(17, 5).SequenceEqual("CD001"u8) ||
            !Both(pvd, 16 + 158) || !Both(pvd, 16 + 166)) return found;
        var pending = new Queue<(long Lba, long Bytes)>(); pending.Enqueue((Le(pvd, 16 + 158), Le(pvd, 16 + 166)));
        var visited = new HashSet<long>(); bool hasCompanion = false; int pages = 0;
        void Records(byte[] data, bool nested, int depth)
        {
            if (depth > 4) return;
            for (int at = 0; at + 34 <= data.Length && data[at] != 0;)
            {
                int size = data[at]; if (size < 34 || at + size > data.Length) return;
                var r = data.AsSpan(at, size).ToArray(); int tail = 33 + r[32] + (r[32] % 2 == 0 ? 1 : 0);
                if (tail > size || !Both(r, 2) || !Both(r, 10)) return;
                long lba = Le(r, 2), bytes = Le(r, 10);
                if (lba >= sectors || bytes > (sectors - lba) * 2048) return;
                string name = Encoding.ASCII.GetString(r, 33, r[32]).Split(';')[0];
                if (name.StartsWith("MFINT", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".DLL", StringComparison.OrdinalIgnoreCase)) hasCompanion = true;
                if (name.StartsWith("MFIMP", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".DLL", StringComparison.OrdinalIgnoreCase) &&
                    bytes >= 64 * 2048 && bytes <= 512 * 2048) found.Add(new(lba, bytes));
                if (!nested && (r[25] & 2) != 0 && r[32] > 1) pending.Enqueue((lba, bytes));
                if (tail + 34 <= size) Records(r.AsSpan(tail).ToArray(), true, depth + 1);
                at += size;
            }
        }
        while (pending.TryDequeue(out var directory))
        {
            if (directory.Lba < 0 || directory.Bytes <= 0 || directory.Bytes > 1024 * 1024 || directory.Lba + (directory.Bytes + 2047) / 2048 > sectors) continue;
            for (long n = 0; n < (directory.Bytes + 2047) / 2048; n++)
            {
                token.ThrowIfCancellationRequested(); long lba = directory.Lba + n;
                if (!visited.Add(lba)) continue; if (++pages > 4096) return [];
                var frame = read(lba); if (frame[15] != 1) return [];
                Records(frame.AsSpan(16, (int)Math.Min(2048, directory.Bytes - n * 2048)).ToArray(), false, 0);
            }
        }
        return hasCompanion ? found.Distinct().ToList() : [];
    }
}
