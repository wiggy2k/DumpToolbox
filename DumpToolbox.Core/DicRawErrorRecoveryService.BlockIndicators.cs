namespace DumpToolbox.Core;

public sealed partial class DicRawErrorRecoveryService
{
    // EccEdc states that upper bits exist but omits their exact value. Trial the
    // seven nonzero combinations; never commit a guess without full target hashes.
    private static async Task<HashCalculationResult?> TryBlockIndicatorModesAsync(
        SkeletonInspectionResult inspection, string image, IReadOnlyList<ImageBytePatch> captures,
        IReadOnlySet<long> capturedLbas, Func<IReadOnlyList<ImageBytePatch>, Task<HashCalculationResult?>> accept,
        IProgress<string>? progress, CancellationToken token)
    {
        var options = new List<ImageBytePatch[]>();
        var fillHeaderOptions = new List<IReadOnlyList<ImageBytePatch>> { captures };
        // The EccEdc fill record proves bytes 16..2351 but omits the header's
        // mode. An importer without track geometry leaves that header zeroed.
        // Test canonical Mode 1/2 headers as bounded, hash-only candidates and
        // combine them with independent logged block-indicator repairs.
        var loggedFillBodies = (inspection.DicLoggedFill55ExceptHeaderLbas ?? new HashSet<long>()).Concat(inspection.DicFill55ExceptHeaderLbas ?? new HashSet<long>()).ToHashSet();
        if (loggedFillBodies.Count is > 0 and <= 32)
        {
            using var input = File.OpenRead(image);
            var mode1 = new List<ImageBytePatch>(captures); var mode2 = new List<ImageBytePatch>(captures);
            foreach (long lba in loggedFillBodies)
            {
                if (capturedLbas.Contains(lba) || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true) continue;
                byte[]? loggedHeader = null;
                if (inspection.DicRawHeaderOverrides?.TryGetValue(lba, out loggedHeader) == true && loggedHeader.Length >= 4) continue;
                long offset = (lba - inspection.BaseLba) * 2352;
                if (offset < 0 || offset + 2352 > input.Length) continue;
                var before = new byte[2352]; input.Position = offset; input.ReadExactly(before);
                if (before.AsSpan(0, 16).ContainsAnyExcept((byte)0) ||
                    before.AsSpan(16).ContainsAnyExcept((byte)0x55) && before.AsSpan(16).ContainsAnyExcept((byte)0)) continue;
                var header1 = new byte[2352];
                SkeletonResurrectionService.BuildMode1Sector(lba, new byte[2048], header1);
                if (loggedHeader is { Length: 3 }) loggedHeader.CopyTo(header1, 12);
                // Some unknown-frame resurrection paths zero the body as well.
                // The explicit EccEdc record still proves every one of these bytes.
                header1.AsSpan(16).Fill(0x55);
                var header2 = (byte[])header1.Clone(); header2[15] = 2;
                mode1.Add(new(offset, before, header1)); mode2.Add(new(offset, before, header2));
            }
            if (mode1.Count > captures.Count) { fillHeaderOptions.Add(mode1); fillHeaderOptions.Add(mode2); }
        }
        using (var input = File.OpenRead(image))
        foreach (long lba in inspection.DicBlockIndicatorLbas.OrderBy(l => l))
        {
            token.ThrowIfCancellationRequested();
            if (capturedLbas.Contains(lba) || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true) continue;
            if (inspection.DicRawHeaderOverrides?.TryGetValue(lba, out var header) == true && header.Length >= 4) continue;
            long offset = (lba - inspection.BaseLba) * 2352;
            if (offset < 0 || offset + 2352 > input.Length) continue;
            var original = new byte[2352]; input.Position = offset; input.ReadExactly(original);
            int mode = original[15] & 0x1f;
            if (mode is not (1 or 2)) continue;
            var alternatives = new ImageBytePatch[7];
            for (int bits = 1; bits <= 7; bits++)
            {
                var replacement = (byte[])original.Clone(); replacement[15] = (byte)(mode | bits << 5);
                // Mode 1 includes the complete header in its EDC and ECC. Mode 2
                // deliberately excludes it, so preserve its body (including noEDC).
                if (mode == 1) SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement);
                alternatives[bits - 1] = new(offset, original, replacement);
            }
            options.Add(alternatives);
        }
        if (options.Count == 0)
        {
            foreach (var proposal in fillHeaderOptions.Skip(1))
                if (await accept(proposal) is { } fillHashes) return fillHashes;
            return null;
        }
        bool independent = options.Count <= 4;
        int count = independent ? (int)Math.Pow(7, options.Count) : 7;
        progress?.Report($"RAW BLOCK INDICATORS: Testing {count:N0} " +
            (independent ? "independent" : "uniform (more than four affected sectors; independent combinations not exhausted)") +
            $" Mode-byte combinations across {options.Count} logged sector(s), with available exact captures. Every supplied target hash must match.");
        foreach (var captureVariant in fillHeaderOptions)
        for (int trial = 0; trial < count; trial++)
        {
            token.ThrowIfCancellationRequested();
            int value = trial; var proposal = new List<ImageBytePatch>(captureVariant);
            foreach (var sectorOptions in options)
            {
                proposal.Add(sectorOptions[independent ? value % 7 : trial]);
                if (independent) value /= 7;
            }
            if (await accept(proposal) is { } hashes)
            {
                progress?.Report("RAW BLOCK INDICATORS MATCHED: Logged mode classes resolved by a Mode-byte combination; every supplied target hash verifies.");
                return hashes;
            }
        }
        progress?.Report($"RAW BLOCK INDICATORS: No complete target match among {count:N0} tested Mode-byte combinations; unverified guesses were not applied. Other payload or raw-sector differences may remain.");
        return null;
    }
}
