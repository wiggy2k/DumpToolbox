using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Hash-verified uniform runs in canonical unused Mode 1 data sectors.</summary>
public sealed class DicDataPaddingFillRecoveryService
{
    internal int CrcScreens { get; private set; }
    internal int Materializations { get; private set; }
    internal bool SearchBudgetReached { get; private set; }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); CrcScreens = Materializations = 0; SearchBudgetReached = false; string? candidate = null;
        bool Valid(string? s, int n) => string.IsNullOrWhiteSpace(s) || Regex.IsMatch(s, "^[0-9A-Fa-f]{" + n + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.BaseLba != 0 || inspection.SectorSize != 2352 || inspection.SectorCount is < 32 or > 450000 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !File.Exists(imagePath) || baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            !baseline.Hashes.TryGetValue("CRC32", out string? text) || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            DateTime written = File.GetLastWriteTimeUtc(imagePath);
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            var protection = DicLogImportService.ReadFilesystemProtection(active, cancellationToken);
            using var input = File.OpenRead(imagePath); byte[] Read(long lba) { var b = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(b); return b; }
            byte[] descriptor = Read(16); int user = EmptyOrCanonicalUser(descriptor, 16, requireZero: false); if (user < 0) return null;
            byte[] pvd = descriptor.AsSpan(user, 2048).ToArray();
            if (pvd[0] != 1 || !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8) || pvd[6] != 1 ||
                BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80)) != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(84)) ||
                !known.TryGetValue(16, out var capture) || Enumerable.Range(0, 2048).Any(n => !capture.Known[n] || capture.Data[n] != pvd[n])) return null;
            var files = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0).ToArray();
            if (files.Length == 0 || files.Any(e => e.Extents is { Count: > 1 } || e.ContainsMode2Form2 ||
                e.ExtentLba < 0 || e.ExtentLba + Math.Max(e.PhysicalSectorCount, (e.DataLength + 2047) / 2048) > inspection.SectorCount)) return null;
            long start = Math.Max(19, files.Max(e => e.ExtentLba + Math.Max(e.PhysicalSectorCount, (e.DataLength + 2047) / 2048)));
            start = Math.Max(start, protection.Where(l => l < inspection.SectorCount).DefaultIfEmpty(18).Max() + 1);
            long[] ends = new[] { inspection.SectorCount - 150, (inspection.SectorCount - 150) / 16 * 16 }.Where(e => e > start).Distinct().ToArray();
            if (start >= inspection.SectorCount) return null;
            int total = checked((int)(inspection.SectorCount - start)); var unsafePrefix = new int[total + 1]; byte[]? template = null;
            var errorCaptures = (inspection.CompanionPaths ?? []).Where(p => p.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                .SelectMany(p => DicRawErrorRecoveryService.ReadCaptures(p, cancellationToken).Keys).ToHashSet();
            for (int n = 0; n < total; n++)
            {
                cancellationToken.ThrowIfCancellationRequested(); long lba = start + n; byte[] before = Read(lba);
                int u = EmptyOrCanonicalUser(before, lba, requireZero: true); if (u < 0) return null;
                bool safe = u == 16 && !protection.Contains(lba) && !errorCaptures.Contains(lba) && !RecipeConflict(inspection, lba) &&
                    (!known.TryGetValue(lba, out var evidence) || !evidence.Known.Any(b => b));
                unsafePrefix[n + 1] = unsafePrefix[n] + (safe ? 0 : 1); if (safe && template is null) template = before;
            }
            if (template is null) return null;
            uint[] delta = Enumerable.Range(0, 8).Select(bit => Crc32.Compute(template) ^ Crc32.Compute(Fill(template, (byte)(1 << bit)))).ToArray();
            var step = Crc32.CreateShiftOperator(2352); string nativeStamp = Stamp(known);
            var attempted = new HashSet<(long First, long End, int Fill)>();
            async Task<HashCalculationResult?> VerifyRange(long first, long end, int fill)
            {
                if (!attempted.Add((first, end, fill))) return null;
                if (Materializations >= 512) { SearchBudgetReached = true; return null; }
                Materializations++;
                int length = checked((int)(end - first));
                        var patches = new List<ImageBytePatch>(length);
                        for (long lba = first; lba < end; lba++) { byte[] before = Read(lba); patches.Add(new(lba * 2352, before, Fill(before, (byte)fill))); }
                        progress?.Report($"DATA PADDING: Testing uniform byte {fill:X2} across {length} unused Mode 1 sector(s), retaining {inspection.SectorCount - end} trailing sectors; checking every supplied hash.");
                        candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".data-padding-candidate";
                        await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                            new(new(true, 0, 0, 0, "Uniform data padding with retained trailing area", []), patches), cancellationToken: cancellationToken);
                        var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                        bool Match(string name, string? value) => string.IsNullOrWhiteSpace(value) || hashes.Hashes[name].Equals(value, StringComparison.OrdinalIgnoreCase);
                        if (hashes.FileLength != baseline.FileLength || !Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1))
                        { File.Delete(candidate); candidate = null; return null; }
                        if (File.GetLastWriteTimeUtc(imagePath) != written || nativeStamp != Stamp(DicLogImportService.ReadFillEvidence(active, cancellationToken))) throw new InvalidDataException("Native evidence or baseline changed during verification");
                        foreach (var patch in patches) { byte[] current = Read(patch.Offset / 2352); if (!current.AsSpan().SequenceEqual(patch.Original)) return null; }
                        input.Dispose(); cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true); candidate = null;
                        progress?.Report($"DATA PADDING MATCHED: byte {fill:X2}, {length} sector(s), retained trailing area {inspection.SectorCount - end}; size and every supplied target hash match. Position and byte value were hash-selected, not predicted from a writer version.");
                        return hashes with { FilePath = imagePath };
            }
            foreach (long end in ends)
            {
                int available = checked((int)(end - start));
                // Use the existing 155-sector search budget at either edge of
                // the native unused area, without predicting a mastering size.
                var lengths = Enumerable.Range(1, Math.Min(155, available)).Concat(
                    Enumerable.Range(0, Math.Min(155, available - 1) + 1).Select(skip => available - skip)).ToHashSet();
                var aggregate = new uint[8]; var suffix = Crc32.CreateShiftOperator((inspection.SectorCount - end) * 2352);
                for (int length = 1; length <= available; length++)
                {
                    if ((length & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    for (int bit = 0; bit < 8; bit++) aggregate[bit] = step.Apply(aggregate[bit]) ^ delta[bit];
                    if (!lengths.Contains(length) || unsafePrefix[available] != unsafePrefix[available - length]) continue;
                    var shifted = aggregate.Select(d => suffix.Apply(d)).ToArray(); var fills = new uint[256]; long first = end - length;
                    for (int fill = 1; fill <= 255; fill++)
                    {
                        cancellationToken.ThrowIfCancellationRequested(); int bit = BitOperations.TrailingZeroCount((uint)fill);
                        fills[fill] = fills[fill & (fill - 1)] ^ shifted[bit]; CrcScreens++;
                        if ((initial ^ fills[fill]) != wanted) continue;
                        var matched = await VerifyRange(first, end, fill);
                        if (matched is not null) return matched;
                        if (SearchBudgetReached) return null;
                    }
                }
            }
            // The earlier edge trials are fast, evidence-backed layouts. This
            // fallback covers every start/end pair and every nonzero byte for
            // ONE uniform run, with fixed native framing. Prefix CRC vectors
            // turn the quadratic interval space into 255 linear hash lookups.
            if (total > 65536)
            {
                SearchBudgetReached = true;
                progress?.Report("DATA PADDING: Exhaustive uniform-run fallback deferred: unused area exceeds 65,536 sectors; edge trials alone do not exhaust this model.");
                return null;
            }
            progress?.Report($"DATA PADDING: Exhausting uniform-run positions and byte values in {total} native unused sectors using CRC screening.");
            var vectors = Enumerable.Range(0, 8).Select(_ => new uint[total + 1]).ToArray(); var weighted = delta.ToArray();
            for (int n = total - 1; n >= 0; n--)
            {
                if ((n & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (int bit = 0; bit < 8; bit++) { vectors[bit][n] = vectors[bit][n + 1] ^ weighted[bit]; weighted[bit] = step.Apply(weighted[bit]); }
            }
            var prefixes = new uint[total + 1]; var firstByPrefix = new Dictionary<uint, int>(total + 1);
            var repeatedPrefixes = new Dictionary<uint, List<int>>(); uint wantedDelta = initial ^ wanted;
            for (int fill = 1; fill <= 255; fill++)
            {
                cancellationToken.ThrowIfCancellationRequested(); Array.Clear(prefixes); firstByPrefix.Clear(); repeatedPrefixes.Clear();
                for (int bit = 0; bit < 8; bit++) if ((fill & (1 << bit)) != 0)
                    for (int n = 0; n <= total; n++) prefixes[n] ^= vectors[bit][n];
                for (int end = 0; end <= total; end++)
                {
                    if ((end & 255) == 0) cancellationToken.ThrowIfCancellationRequested(); CrcScreens++;
                    uint current = prefixes[end];
                    if (end > 0 && unsafePrefix[end] != unsafePrefix[end - 1]) { firstByPrefix.Clear(); repeatedPrefixes.Clear(); }
                    else if (firstByPrefix.TryGetValue(current ^ wantedDelta, out int first))
                    {
                        IEnumerable<int> starts = new[] { first };
                        if (repeatedPrefixes.TryGetValue(current ^ wantedDelta, out var additional)) starts = starts.Concat(additional);
                        foreach (int n in starts)
                        {
                            var matched = await VerifyRange(start + n, start + end, fill);
                            if (matched is not null) return matched;
                            if (SearchBudgetReached) { progress?.Report("DATA PADDING: Exhaustive fallback deferred after 512 CRC survivors; no unverified candidate was accepted."); return null; }
                        }
                    }
                    if (!firstByPrefix.TryAdd(current, end))
                    { if (!repeatedPrefixes.TryGetValue(current, out var repeats)) repeatedPrefixes[current] = repeats = []; repeats.Add(end); }
                }
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException or OverflowException)
        { progress?.Report("DATA PADDING declined: " + error.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }

    private static bool RecipeConflict(SkeletonInspectionResult i, long lba) => i.DicExactMainInfoLbas?.Contains(lba) == true ||
        i.DicExactRawSectorOverrides?.ContainsKey(lba) == true || i.DicExactZeroSectorLbas?.Contains(lba) == true ||
        i.DicFill55ExceptHeaderLbas?.Contains(lba) == true || i.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true ||
        i.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true || i.DicMode2Form1QFaultLbas?.Contains(lba) == true ||
        i.NoEdcLbas?.Contains(lba) == true || i.DicBlockIndicatorLbas.Contains(lba) || i.DicMode1ReservedOverrides.ContainsKey(lba);
    private static byte[] Fill(byte[] before, byte value)
    { var after = before.ToArray(); after.AsSpan(16, 2048).Fill(value); SkeletonResurrectionService.RebuildForm1ProtectionFields(after); return after; }
    private static int EmptyOrCanonicalUser(byte[] frame, long lba, bool requireZero)
    {
        int user = frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1; if (user < 0) return -1;
        var header = new byte[2352]; CdRawSectorCodec.InitializeSector(header, lba, frame[15]);
        if (!header.AsSpan(0, 16).SequenceEqual(frame.AsSpan(0, 16)) || user == 16 && frame.AsSpan(2068, 8).IndexOfAnyExcept((byte)0) >= 0 ||
            user == 24 && !frame.AsSpan(16, 4).SequenceEqual(frame.AsSpan(20, 4)) || requireZero && frame.AsSpan(user, 2048).IndexOfAnyExcept((byte)0) >= 0) return -1;
        var check = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(check); return check.AsSpan().SequenceEqual(frame) ? user : -1;
    }
    private static string Stamp(IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in known.OrderBy(p => p.Key)) { hash.AppendData(BitConverter.GetBytes(p.Key)); hash.AppendData(p.Value.Data); hash.AppendData(p.Value.Known.Select(v => v ? (byte)1 : (byte)0).ToArray()); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
