using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Bounded version-field recovery using the existing Personal Scribe banner format.</summary>
public sealed class DicPersonalScribeRecoveryService
{
    internal int MaterializationsAttempted { get; private set; }
    internal int DistinctCrcCandidates { get; private set; }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MaterializationsAttempted = DistinctCrcCandidates = 0;
        bool Valid(string? s, int n) => string.IsNullOrWhiteSpace(s) || Regex.IsMatch(s, "^[0-9A-Fa-f]{" + n + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.ImageKind != SkeletonImageKind.Raw2352 || inspection.SectorSize != 2352 || inspection.SectorCount < 17 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !File.Exists(imagePath) || baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            byte[] original = new byte[2352], descriptor = new byte[2352];
            using (var input = File.OpenRead(imagePath))
            { input.Position = 15 * 2352; input.ReadExactly(original); input.ReadExactly(descriptor); }
            int pvdUser = LoggedUserOffset(active, descriptor, 16), user = LoggedUserOffset(active, original, 15);
            if (user < 0 || pvdUser < 0 || original.AsSpan(user, 2048).IndexOfAnyExcept((byte)0) >= 0 ||
                descriptor[pvdUser] != 1 || !descriptor.AsSpan(pvdUser + 1, 5).SequenceEqual("CD001"u8) || descriptor[pvdUser + 6] != 1 ||
                Encoding.ASCII.GetString(descriptor, pvdUser + 8, 32).TrimEnd(' ', '\0') != "CD-RTOS CD-BRIDGE" ||
                active.DicUnresolvedEccEdcMismatchLbas?.Contains(15) == true || active.DicBlockIndicatorLbas.Contains(15)) return null;
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            if (!known.TryGetValue(16, out var k) || k.Known.Length < 2048 || k.Data.Length < 2048 ||
                Enumerable.Range(0, 2048).Any(n => !k.Known[n] || k.Data[n] != descriptor[pvdUser + n])) return null;
            var protection = DicLogImportService.ReadFilesystemProtection(active, cancellationToken);
            var window = new HashSet<long> { 15 };
            var screen = new ImageCrc32Patches(baseline.FileLength, initial);
            var candidates = new List<(string Version, ImageBytePatch Patch)>();
            foreach (var template in SkeletonResurrectionService.PersonalScribeVersionCandidates())
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] replacement = original.ToArray(); Encoding.ASCII.GetBytes(template.Text).CopyTo(replacement, user);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, active.DicMode2Form1QFaultLbas?.Contains(15) == true);
                SkeletonResurrectionService.ApplyDicFinalSectorRecipes(active, 15, replacement);
                var patch = new ImageBytePatch(15 * 2352, original, replacement);
                if (!DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, patch, window, protection, known) ||
                    screen.Calculate([patch]) != wanted) continue;
                candidates.Add((template.Version, patch));
                if (candidates.Count > 4) return null;
            }
            DistinctCrcCandidates = candidates.Count;
            if (candidates.Count == 0) return null;
            progress?.Report($"PERSONAL SCRIBE: Existing banner format and bounded version fields yielded {candidates.Count} CRC candidate(s); checking every supplied target hash.");
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested(); MaterializationsAttempted++;
                var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline,
                    new(true, 0, 0, 0, "Known Personal Scribe banner with hash-selected version field", []), [candidate.Patch], cancellationToken);
                if (result is null) continue;
                progress?.Report($"PERSONAL SCRIBE: Restored the known banner format with version {candidate.Version} in system sector 15; size and every supplied target hash match. Version was selected by hashes, not inferred from the logs.");
                return result;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("PERSONAL SCRIBE: Candidate declined: " + error.Message); return null; }
    }

    private static int LoggedUserOffset(SkeletonInspectionResult inspection, byte[] frame, long lba)
    {
        int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
        if (user < 0 || frame[0] != 0 || frame[11] != 0 || frame.AsSpan(1, 10).IndexOfAnyExcept((byte)255) >= 0 ||
            user == 16 && frame.AsSpan(2068, 8).IndexOfAnyExcept((byte)0) >= 0 ||
            user == 24 && !frame.AsSpan(16, 4).SequenceEqual(frame.AsSpan(20, 4))) return -1;
        long address = lba + 150; byte Bcd(long n) => (byte)((n / 10 << 4) | n % 10);
        if (frame[12] != Bcd(address / 4500) || frame[13] != Bcd(address / 75 % 60) || frame[14] != Bcd(address % 75)) return -1;
        byte[] check = frame.ToArray();
        SkeletonResurrectionService.RebuildForm1ProtectionFields(check, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
        SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, lba, check);
        return check.AsSpan().SequenceEqual(frame) ? user : -1;
    }
}
