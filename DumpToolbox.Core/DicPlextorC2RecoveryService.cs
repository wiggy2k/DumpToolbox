using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Reproduces a logged drive interpolation fault, never a mastering default.</summary>
public sealed class DicPlextorC2RecoveryService
{
    private static IEnumerable<string> ErrorLogs(SkeletonInspectionResult inspection) =>
        (inspection.CompanionPaths ?? []).Select(p => p.EndsWith("_disc.txt", StringComparison.OrdinalIgnoreCase)
            ? p[..^"_disc.txt".Length] + "_c2Error.txt" : p)
        .Where(p => p.EndsWith("_c2Error.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p)).Distinct();

    public static IReadOnlyList<long> FindAffectedSectors(SkeletonInspectionResult inspection)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352) return [];
        return ErrorLogs(inspection)
            .SelectMany(File.ReadLines).Where(line => line.Contains("Detected C2 error", StringComparison.OrdinalIgnoreCase))
            .Select(line => Regex.Match(line, @"LBA\[(\d+)(?:,|\])"))
            .Where(m => m.Success).Select(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().Order().ToArray();
    }

    public static string? GetMissingBitmapPath(SkeletonInspectionResult inspection)
    {
        if (FindAffectedSectors(inspection).Count == 0) return null;
        foreach (string log in ErrorLogs(inspection))
        {
            if (!File.ReadLines(log).Any(line => line.Contains("Detected C2 error", StringComparison.OrdinalIgnoreCase))) continue;
            string bitmap = log[..^"_c2Error.txt".Length] + ".c2";
            if (!File.Exists(bitmap)) return bitmap;
        }
        return null;
    }

    public static string MissingBitmapMessage(string bitmap) =>
        $"Missing C2 file: {Path.GetFileName(bitmap)}. Add it to the DIC log folder to recreate the recorded error. The error log alone does not locate the affected bytes.";

    internal static byte[] Interpolate(byte[] original, IReadOnlySet<int> flagged)
    {
        if (original.Length != 2352 || original[15] != 1 || flagged.Count != 24)
            throw new InvalidOperationException("The supported C2 recipe requires a Mode 1 sector and 24 marked bytes.");
        int[] starts = flagged.Select(p => p / 4 * 4).Distinct().Order().ToArray();
        if (starts.Any(p => p < 20 || p + 8 > 2064 || !Enumerable.Range(p, 4).All(flagged.Contains)))
            throw new InvalidOperationException("C2 pointers do not identify complete stereo samples inside the payload.");
        var encoded = (byte[])original.Clone();
        CdPregapScrambleService.ScrambleSectorInPlace(encoded);
        var result = (byte[])encoded.Clone();
        for (int i = 0; i < starts.Length;)
        {
            int first = starts[i], last = first; i++;
            while (i < starts.Length && starts[i] == last + 4) last = starts[i++];
            int before = first - 4, after = last + 4, steps = (after - before) / 4;
            for (int p = first; p <= last; p += 4)
                for (int channel = 0; channel < 2; channel++)
                {
                    int a = BinaryPrimitives.ReadInt16LittleEndian(encoded.AsSpan(before + channel * 2));
                    int b = BinaryPrimitives.ReadInt16LittleEndian(encoded.AsSpan(after + channel * 2));
                    int step = (p - before) / 4;
                    short value = (short)Math.Floor(((double)a * (steps - step) + (double)b * step) / steps);
                    BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(p + channel * 2), value);
                }
        }
        CdPregapScrambleService.ScrambleSectorInPlace(result);
        return result; // Retain the pre-interpolation EDC/ECC deliberately.
    }

    public static bool HasUnreproducedFault(SkeletonInspectionResult inspection, string imagePath)
    {
        using var image = File.OpenRead(imagePath);
        foreach (long lba in FindAffectedSectors(inspection))
        {
            long offset = (lba - inspection.BaseLba) * 2352;
            if (offset < 0 || offset + 2352 > image.Length) continue;
            var frame = new byte[2352]; image.Position = offset; image.ReadExactly(frame);
            if (frame[15] != 1) continue;
            var canonical = (byte[])frame.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(canonical.AsSpan(2064), CdRawSectorCodec.ComputeEdc(canonical.AsSpan(0, 2064)));
            CdRawSectorCodec.GenerateEcc(canonical, false);
            if (canonical.AsSpan().SequenceEqual(frame)) return true;
        }
        return false;
    }

    public async Task<HashCalculationResult?> TryCreateVersionsAsync(SkeletonInspectionResult inspection, string imagePath,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default, string? cookedDonorPath = null)
    {
        if (GetMissingBitmapPath(inspection) is string missing)
            throw new FileNotFoundException(MissingBitmapMessage(missing), missing);
        var direct = await TryCurrentImageAsync(inspection, imagePath, progress, cancellationToken);
        if (direct is not null || string.IsNullOrWhiteSpace(cookedDonorPath) || !File.Exists(cookedDonorPath) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.BaseLba != 0 || FindAffectedSectors(inspection).Count == 0 ||
            new FileInfo(cookedDonorPath).Length != inspection.SectorCount * 2048) return direct;
        // A different payload source cannot resolve an unknown C2 stream layout.
        if (ReadAlignmentPlans(inspection, out _, out _).Count == 0) return null;
        // The original mode comes from EccEdc, never the ISO's XA marker.
        string? ecc = (inspection.CompanionPaths ?? []).FirstOrDefault(p => p.EndsWith("EccEdc.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p));
        if (ecc is null) return null;
        var mode1 = new HashSet<long>();
        foreach (string line in File.ReadLines(ecc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = Regex.Match(line, @"LBA\[(\d+),");
            if (!address.Success || !line.Contains("mode", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Regex.IsMatch(line, @"\bmode\s*1\b", RegexOptions.IgnoreCase)) return null;
            mode1.Add(long.Parse(address.Groups[1].Value, CultureInfo.InvariantCulture));
        }
        if (mode1.Count != inspection.SectorCount || mode1.Min() != 0 || mode1.Max() != inspection.SectorCount - 1) return null;
        using (var donor = File.OpenRead(cookedDonorPath))
        using (var current = File.OpenRead(imagePath))
        {
            var a = new byte[2048]; var b = new byte[2048];
            donor.Position = 16 * 2048; donor.ReadExactly(a);
            current.Position = 16 * 2352 + 16; current.ReadExactly(b);
            if (!a.AsSpan().SequenceEqual(b)) return null;
        }
        string trial = imagePath + $".{Guid.NewGuid():N}.iso-c2.bin";
        string? correctedTrial = null;
        try
        {
            progress?.Report("C2: Testing the complete cooked donor as a candidate, including its optional regions; EccEdc confirms Mode 1. Generated framing is a hypothesis, not captured raw evidence.");
            await new Iso2BinService().ConvertAsync(cookedDonorPath, trial, Iso2BinModeSelection.Mode1, cancellationToken: cancellationToken);
            // Complete DIC captures remain authoritative over generated ISO framing.
            var captures = DicRawErrorRecoveryService.PreviewCapturedSectorPatches(inspection, trial, cancellationToken);
            using (var raw = File.OpenWrite(trial))
            {
                foreach (var patch in captures) { raw.Position = patch.Offset; raw.Write(patch.Replacement); }
                foreach (var pair in inspection.DicExactRawSectorOverrides ?? new Dictionary<long, byte[]>())
                {
                    long position = (pair.Key - inspection.BaseLba) * 2352;
                    if (pair.Value.Length != 2352 || position < 0 || position + 2352 > raw.Length) continue;
                    raw.Position = position; raw.Write(pair.Value);
                }
            }
            var recovered = await TryCurrentImageAsync(inspection, trial, progress, cancellationToken);
            if (recovered is null) return null;
            correctedTrial = Directory.EnumerateFiles(Path.GetDirectoryName(trial)!, Path.GetFileNameWithoutExtension(trial) + ".corrected-*.bin").Single();
            cancellationToken.ThrowIfCancellationRequested();
            string corrected = Path.Combine(Path.GetDirectoryName(imagePath)!, Path.GetFileNameWithoutExtension(imagePath) + $".corrected-{Guid.NewGuid():N}.bin");
            File.Move(correctedTrial, corrected); correctedTrial = null;
            File.Move(trial, imagePath, true);
            progress?.Report($"C2: Complete ISO candidate matched every supplied target hash. Verified corrupt BIN: {imagePath}; corrected alternative: {corrected}");
            return recovered with { FilePath = imagePath };
        }
        finally
        {
            if (File.Exists(trial)) File.Delete(trial);
            if (correctedTrial is not null && File.Exists(correctedTrial)) File.Delete(correctedTrial);
        }
    }

    private static IReadOnlyList<DicC2Alignment> ReadAlignmentPlans(SkeletonInspectionResult inspection,
        out string bitmapPath, out string reason)
    {
        bitmapPath = ""; reason = "";
        string? log = ErrorLogs(inspection).FirstOrDefault();
        if (log is null) { reason = "No C2 error log."; return []; }
        string stem = log[..^"_c2Error.txt".Length];
        bitmapPath = stem + ".c2";
        string discPath = stem + "_disc.txt", drivePath = stem + "_drive.txt";
        if (!File.Exists(discPath) || !File.Exists(drivePath) || !File.Exists(bitmapPath) || inspection.BaseLba != 0)
        { reason = "Missing alignment evidence or unsupported track origin."; return []; }
        var offsets = Regex.Matches(File.ReadAllText(discPath), @"Combined Offset\(Byte\)\s+(-?\d+)")
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().ToArray();
        if (offsets.Length != 1) { reason = "Missing or conflicting combined-offset evidence."; return []; }
        return DicC2AlignmentRules.Resolve(stem, inspection.SectorCount, new FileInfo(bitmapPath).Length,
            File.ReadAllText(drivePath), offsets[0], out reason);
    }

    private async Task<HashCalculationResult?> TryCurrentImageAsync(SkeletonInspectionResult inspection, string imagePath,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var affected = FindAffectedSectors(inspection);
        if (affected.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1))
        { progress?.Report("C2: A strong target hash is required before reproducing a corrupt sector."); return null; }
        var plans = ReadAlignmentPlans(inspection, out string bitmapPath, out string reason);
        if (plans.Count == 0) { progress?.Report("C2: " + reason + " No bytes changed."); return null; }
        ImageCrc32Patches? screen = null;
        uint? expectedCrc = null;
        if (uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted))
        {
            var baseline = await new HashCalculationService().CalculateAsync(imagePath, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            screen = new(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16)); expectedCrc = wanted;
        }
        foreach (var plan in plans)
        {
            progress?.Report($"C2: Testing {plan.Description}; bitmap-to-image byte adjustment {plan.ByteAdjustment:+0;-0;0}.");
            if (await TryAlignmentAsync(inspection, imagePath, bitmapPath, affected, plan, screen, expectedCrc, progress, cancellationToken) is { } match)
                return match;
        }
        return null;
    }

    private async Task<HashCalculationResult?> TryAlignmentAsync(SkeletonInspectionResult inspection, string imagePath,
        string bitmapPath, IReadOnlyList<long> affected, DicC2Alignment plan, ImageCrc32Patches? screen, uint? expectedCrc,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (affected.Count > 64) { progress?.Report("C2: More than 64 logged faults; bounded interpolation recovery was skipped."); return null; }
        var patches = new List<ImageBytePatch>();
        using (var image = File.OpenRead(imagePath))
        using (var bitmap = File.OpenRead(bitmapPath))
        {
            if (image.Length != inspection.SectorCount * 2352) return null;
            var rewrites = ErrorLogs(inspection).SelectMany(p => DicC2AlignmentRules.ReadRewrites(p, image.Length)).ToArray();
            var records = new SortedSet<long>();
            foreach (long lba in affected)
                for (long record = lba - plan.FirstReadLba - plan.WindowRadius; record <= lba - plan.FirstReadLba + plan.WindowRadius; record++)
                    if (record >= 0 && (record + 1) * 294 <= bitmap.Length) records.Add(record);
            var marked = new SortedDictionary<long, HashSet<int>>();
            foreach (long record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pointers = new byte[294]; bitmap.Position = record * 294; bitmap.ReadExactly(pointers);
                for (int p = 0; p < pointers.Length; p++) for (int bit = 0; bit < 8; bit++)
                    if ((pointers[p] & (128 >> bit)) != 0)
                    {
                        long c2Byte = record * 294 + p;
                        long adjustment = plan.ByteAdjustment;
                        // Rereads can overwrite a subregion using a different seek origin.
                        // The last logged rewrite wins, just as it does in the bitmap file.
                        foreach (var rewrite in rewrites)
                            if (c2Byte >= rewrite.StartByte && c2Byte <= rewrite.EndByte)
                                adjustment = rewrite.ByteAdjustment + plan.DriveByteAdjustment;
                        long rawByte = c2Byte * 8 + bit + adjustment;
                        if (rawByte < 0 || rawByte >= image.Length) continue;
                        long lba = rawByte / 2352;
                        if (!marked.TryGetValue(lba, out var flags)) marked[lba] = flags = [];
                        flags.Add((int)(rawByte % 2352));
                    }
            }
            if (marked.Count == 0 || marked.Count > 64) return null;
            foreach (var pair in marked)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long position = pair.Key * 2352;
                var original = new byte[2352]; image.Position = position; image.ReadExactly(original);
                // A corrected alternative is meaningful only if the input has canonical protection.
                var canonical = (byte[])original.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(canonical.AsSpan(2064), CdRawSectorCodec.ComputeEdc(canonical.AsSpan(0, 2064)));
                CdRawSectorCodec.GenerateEcc(canonical, false);
                if (original[15] != 1 || !original.AsSpan().SequenceEqual(canonical))
                { progress?.Report("C2: The input sector is already noncanonical; a clean payload source is needed to generate both versions."); return null; }
                try
                {
                    var replacement = Interpolate(original, pair.Value);
                    if (!original.AsSpan().SequenceEqual(replacement)) patches.Add(new(position, original, replacement));
                }
                catch (InvalidOperationException ex) { progress?.Report("C2: " + ex.Message); return null; }
            }
        }
        if (patches.Count == 0) return null;
        if (screen is not null && screen.Calculate(patches) != expectedCrc)
        { progress?.Report("C2: Alignment candidate does not match the target CRC; skipped writing a full trial image."); return null; }
        string candidate = imagePath + $".{Guid.NewGuid():N}.c2-candidate";
        string corrected = Path.Combine(Path.GetDirectoryName(imagePath)!, Path.GetFileNameWithoutExtension(imagePath) + $".corrected-{Guid.NewGuid():N}.bin");
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "logged Plextor interpolation", []), patches), cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || hashes.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != inspection.SectorCount * 2352 || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1))
            { progress?.Report("C2: Sector-error trial did not match the whole-image hashes; other regions may still differ. Output unchanged."); return null; }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(imagePath, corrected);
            try { File.Move(candidate, imagePath); }
            catch { File.Move(corrected, imagePath); throw; }
            progress?.Report($"C2: Reproduced corrupt sector(s) match every supplied target hash: {imagePath}");
            progress?.Report($"C2: Corrected candidate (before drive interpolation; not the Redump error image): {corrected}");
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
