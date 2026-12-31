using System.Globalization;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Replays complete error-log captures and bounded, hash-proven Q-byte faults.</summary>
public sealed partial class DicRawErrorRecoveryService
{
    // Set only by the complete-source repair path; file-only rebuilding must
    // retain its allocation guard for unknown gap payloads.
    internal bool SourceCoversTrackPayload { get; init; }
    internal static IReadOnlyDictionary<long, byte[]> ReadCaptures(string path, CancellationToken token = default)
    {
        var result = new Dictionary<long, byte[]>();
        long? lba = null, contextLba = null; bool skipDescrambling = false, contextSkip = false;
        byte[] data = new byte[2352]; bool[] known = new bool[2352];
        void Flush()
        {
            if (lba is long address && known.All(value => value))
            {
                var frame = (byte[])data.Clone();
                if (!skipDescrambling && !AddressMatches(frame, address))
                {
                    var decoded = (byte[])frame.Clone(); CdPregapScrambleService.ScrambleSectorInPlace(decoded);
                    if (AddressMatches(decoded, address)) frame = decoded;
                }
                if (result.Count < 4096 || result.ContainsKey(address)) result[address] = frame;
            }
            lba = null; data = new byte[2352]; known = new bool[2352];
        }
        foreach (string line in File.ReadLines(path))
        {
            token.ThrowIfCancellationRequested();
            var heading = Regex.Match(line, @"^=+ LBA\[(\d+),.*Main Channel", RegexOptions.CultureInvariant);
            if (heading.Success) { Flush(); lba = long.Parse(heading.Groups[1].Value, CultureInfo.InvariantCulture); skipDescrambling = contextLba == lba && contextSkip; continue; }
            var context = Regex.Match(line, @"^LBA\[(\d+),", RegexOptions.CultureInvariant);
            if (context.Success)
            {
                Flush(); contextLba = long.Parse(context.Groups[1].Value, CultureInfo.InvariantCulture);
                contextSkip = line.Contains("Skip descrambling", StringComparison.OrdinalIgnoreCase); continue;
            }
            if (line.StartsWith("LBA[", StringComparison.Ordinal) || line.StartsWith("==========", StringComparison.Ordinal)) { Flush(); continue; }
            if (lba is null) continue;
            var row = Regex.Match(line, @"^([0-9A-Fa-f]{4,8})\s*:\s*((?:[0-9A-Fa-f]{2}(?:\s+|$)){1,16})", RegexOptions.CultureInvariant);
            if (!row.Success || !int.TryParse(row.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int offset) || offset >= 2352) continue;
            var bytes = row.Groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (int p = 0; p < bytes.Length && offset + p < 2352; p++)
            {
                data[offset + p] = byte.Parse(bytes[p], NumberStyles.HexNumber, CultureInfo.InvariantCulture); known[offset + p] = true;
            }
        }
        Flush(); return result;
    }

    private static bool AddressMatches(byte[] frame, long lba)
    {
        if (frame[0] != 0 || frame[11] != 0 || !frame.AsSpan(1, 10).SequenceEqual(new byte[] { 255,255,255,255,255,255,255,255,255,255 })) return false;
        static int Bcd(byte value) => (value & 15) <= 9 && (value >> 4) <= 9 ? (value >> 4) * 10 + (value & 15) : -1;
        int m = Bcd(frame[12]), s = Bcd(frame[13]), f = Bcd(frame[14]);
        return m >= 0 && s is >= 0 and < 60 && f is >= 0 and < 75 && (long)m * 4500 + s * 75 + f - 150 == lba;
    }

    public static IReadOnlyList<ImageBytePatch> PreviewCapturedSectorPatches(SkeletonInspectionResult inspection,
        string imagePath, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352) return [];
        var captures = new Dictionary<long, byte[]>();
        foreach (string log in (inspection.CompanionPaths ?? []).Where(path => path.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(path)))
            foreach (var pair in ReadCaptures(log, cancellationToken)) captures[pair.Key] = pair.Value;
        return BuildCapturePatches(inspection, imagePath, captures, cancellationToken);
    }

    private static List<ImageBytePatch> BuildCapturePatches(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<long, byte[]> captures, CancellationToken token)
    {
        var patches = new List<ImageBytePatch>();
        using var stream = File.OpenRead(imagePath);
        foreach (var pair in captures.OrderBy(pair => pair.Key))
        {
            token.ThrowIfCancellationRequested();
            long offset = (pair.Key - inspection.BaseLba) * 2352;
            if (offset < 0 || offset + 2352 > stream.Length || inspection.DicExactRawSectorOverrides?.ContainsKey(pair.Key) == true) continue;
            var original = new byte[2352]; stream.Position = offset; stream.ReadExactly(original);
            if (!original.AsSpan().SequenceEqual(pair.Value)) patches.Add(new(offset, original, pair.Value));
        }
        return patches;
    }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, SkeletonSourceMatch>? matches = null,
        IReadOnlyList<IReadOnlyList<ImageBytePatch>>? metadataCandidates = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        if (new FileInfo(imagePath).Length != checked(inspection.SectorCount * 2352)) return null;
        var captures = new Dictionary<long, byte[]>();
        foreach (string log in (inspection.CompanionPaths ?? []).Where(path => path.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(path)))
            foreach (var pair in ReadCaptures(log, cancellationToken)) captures[pair.Key] = pair.Value;
        baselineHashes ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: cancellationToken);
        var screen = new ImageCrc32Patches(new FileInfo(imagePath).Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        var patches = BuildCapturePatches(inspection, imagePath, captures, cancellationToken);
        string candidate = imagePath + $".{Guid.NewGuid():N}.raw-error-candidate";
        IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)>? eofPreviews = null;
        IReadOnlyList<IReadOnlyList<ImageBytePatch>> metadataOptions = metadataCandidates ?? [Array.Empty<ImageBytePatch>()];
        // This checker-wide pattern is independent of the small Q-fault solver.
        // Native captures are protected and no source-file payload is inverted.
        foreach (var metadata in metadataOptions)
        {
            if (!DicCombinedMetadata.TryCombine(patches, metadata, out var context)) continue;
            var inverted = await new DicMode1InvertedOverheadRecoveryService().TryRecoverAsync(inspection,
                imagePath, baselineHashes, progress, cancellationToken, context, captures.Keys.ToHashSet());
            if (inverted is not null) return inverted;
        }
        async Task<HashCalculationResult?> Accept(IReadOnlyList<ImageBytePatch> proposal)
        {
            foreach (var metadata in metadataOptions)
            {
                IReadOnlyList<ImageBytePatch> combined = proposal;
                if (metadata.Count > 0 && !DicCombinedMetadata.TryCombine(proposal, metadata, out combined)) continue;
                if (screen.Calculate(combined) != expected) continue;
                await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                    new(new(true, 0, 0, 0, "error-log raw captures and bounded Q faults", []), combined), cancellationToken: cancellationToken);
                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                if (!Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                File.Move(candidate, imagePath, true);
                progress?.Report($"RAW ERRORS: Logged raw evidence and compatible metadata/parity repairs verify every original image hash ({combined.Count} patch(es)).");
                return hashes;
            }
            return null;
        }
        async Task<HashCalculationResult?> AcceptWithEof(IReadOnlyList<ImageBytePatch> proposal)
        {
            if (await Accept(proposal) is { } direct) return direct;
            if (matches is null) return null;
            if (eofPreviews is null)
            {
                eofPreviews = SkeletonResurrectionService.PreviewEofSlackCandidates(inspection, matches, imagePath, cancellationToken);
                progress?.Report($"RAW/EOF: Combining raw-sector candidates with {Math.Max(0, eofPreviews.Count - 1)} supported EOF recipes; conflicting patches are excluded and every supplied hash must match.");
            }
            foreach (var eof in eofPreviews.Skip(1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DicCombinedMetadata.TryCombine(proposal, eof.Patches, out var combined) &&
                    await Accept(combined) is { } recovered)
                {
                    progress?.Report($"RAW/EOF MATCHED: Raw evidence and {eof.Pattern} jointly match every supplied target hash.");
                    return recovered;
                }
            }
            return null;
        }
        try
        {
            if (patches.Count > 0 && await AcceptWithEof(patches) is { } recovered) return recovered;
            foreach (var terminalXa in PreviewMode2HeaderParity(inspection, imagePath, cancellationToken))
                if (DicCombinedMetadata.TryCombine(patches, terminalXa, out var xaProposal) &&
                    await AcceptWithEof(xaProposal) is { } xaResult)
                {
                    progress?.Report("RAW XA: Logged Mode 2 Form 1 faults match header-inclusive ECC and every supplied target hash; payloads and XA subheaders are unchanged.");
                    return xaResult;
                }
            foreach (var transition in PreviewTerminalScrambleTransitions(inspection, imagePath, cancellationToken))
                if (DicCombinedMetadata.TryCombine(patches, transition, out var terminalProposal) &&
                    await AcceptWithEof(terminalProposal) is { } terminalResult)
                {
                    progress?.Report("RAW ERRORS: A logged terminal CD-scrambling transition preserves the source payloads and matches every supplied target hash.");
                    return terminalResult;
                }
            var filled = PreviewLoggedFilledBodies(inspection, imagePath, cancellationToken);
            if (filled.Count > 0 && DicCombinedMetadata.TryCombine(patches, filled, out var filledWithCaptures) &&
                await AcceptWithEof(filledWithCaptures) is { } filledResult) return filledResult;
            var zeroBodies = PreviewLoggedZeroBodyPatches(inspection, imagePath, cancellationToken);
            if (zeroBodies.Count > 0 && DicCombinedMetadata.TryCombine(patches, zeroBodies, out var zeroWithCaptures) &&
                await AcceptWithEof(zeroWithCaptures) is { } zeroResult) return zeroResult;
            var filledGap = PreviewFilledGapBeforeErrors(inspection, imagePath, matches, cancellationToken);
            if (filledGap.Count > 0 && DicCombinedMetadata.TryCombine(patches, filled, out var bodyAndCaptures) &&
                DicCombinedMetadata.TryCombine(bodyAndCaptures, filledGap, out var bodyAndGap) &&
                await AcceptWithEof(bodyAndGap) is { } gapResult)
            {
                progress?.Report("RAW ERRORS: Logged damaged bodies and a source-derived filled allocation gap match every supplied hash.");
                return gapResult;
            }
            if (await TryBlockIndicatorModesAsync(inspection, imagePath, patches, captures.Keys.ToHashSet(),
                    AcceptWithEof, progress, cancellationToken) is { } blockRecovered) return blockRecovered;
            // Metadata combinations above are bounded proposals, not input to the
            // standalone Q-fault CRC solver below.
            if (metadataCandidates is not null) return null;
            uint crc = screen.Calculate(patches);
            var faulty = (inspection.DicUnresolvedEccEdcMismatchLbas ?? new HashSet<long>()).Where(lba =>
                !captures.ContainsKey(lba) && inspection.DicExactRawSectorOverrides?.ContainsKey(lba) != true &&
                inspection.DicExactZeroSectorLbas?.Contains(lba) != true && inspection.DicFill55ExceptHeaderLbas?.Contains(lba) != true &&
                (SourceCoversTrackPayload || inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && !e.ContainsMode2Form2 &&
                    (e.Extents is { Count: > 0 } ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                        : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048)))).ToArray();
            if (faulty.Length > 4) return null;
            foreach (long lba in faulty)
            {
                long offset = (lba - inspection.BaseLba) * 2352; byte[] frame = new byte[2352];
                using (var stream = File.OpenRead(imagePath)) { if (offset < 0 || offset + 2352 > stream.Length) continue; stream.Position = offset; stream.ReadExactly(frame); }
                if ((frame[15] & 3) is not (1 or 2) || (frame[15] & 3) == 2 && (frame[18] & 32) != 0) continue;
                for (int position = 2248; position < 2351; position++)
                {
                    cancellationToken.ThrowIfCancellationRequested(); var original = frame.AsSpan(position, 2).ToArray(); var vectors = new uint[16];
                    for (int bit = 0; bit < 16; bit++)
                    {
                        var bytes = (byte[])original.Clone(); bytes[bit / 8] ^= (byte)(1 << (bit % 8));
                        vectors[bit] = screen.Calculate([new(offset + position, original, bytes)]) ^ Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16);
                    }
                    if (!Solve(vectors, crc ^ expected, out uint mask) || mask == 0) continue;
                    var replacement = (byte[])original.Clone(); replacement[0] ^= (byte)mask; replacement[1] ^= (byte)(mask >> 8);
                    var proposal = patches.Append(new ImageBytePatch(offset + position, original, replacement)).ToArray();
                    if (await Accept(proposal) is { } corrected) return corrected;
                }
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    internal static bool Solve(uint[] vectors, uint target, out uint mask)
    {
        var basis = new uint[32]; var combinations = new uint[32];
        for (int column = 0; column < vectors.Length; column++)
        {
            uint value = vectors[column], combination = 1u << column;
            for (int bit = 31; bit >= 0; bit--) if ((value & (1u << bit)) != 0)
            {
                if (basis[bit] != 0) { value ^= basis[bit]; combination ^= combinations[bit]; }
                else { basis[bit] = value; combinations[bit] = combination; break; }
            }
        }
        mask = 0;
        for (int bit = 31; bit >= 0; bit--) if ((target & (1u << bit)) != 0)
        {
            if (basis[bit] == 0) return false; target ^= basis[bit]; mask ^= combinations[bit];
        }
        return target == 0;
    }
}
