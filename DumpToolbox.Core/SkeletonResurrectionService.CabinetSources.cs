using System.ComponentModel;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    private static async Task RecoverCabinetImageSourcesAsync(
        SkeletonInspectionResult inspection,
        string imagePath,
        IReadOnlyList<IsoFileExtent> files,
        Dictionary<string, SkeletonSourceMatch> matches,
        IProgress<SkeletonSourceScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        SkeletonContentEntry[] Missing() => inspection.Entries.Where(e => e.CanRestore && !e.IsEmpty &&
            e.SpecialKind == SkeletonSpecialKind.None && !e.ContainsMode2Form2 && e.IsoDeclaredDataLength is null &&
            e.RedumperSha1Candidates is not { Count: > 1 } && IsSha1(e.Sha1) &&
            e.DataLength is > 0 and <= CabinetSourceRecovery.MaximumRecoveredFileLength &&
            !matches.ContainsKey(e.Path)).ToArray();
        // This optional fallback has file-level proof and retains whole-target verification.
        // DIC's filename/size-only records do not qualify.
        if (Missing().Length == 0) return;
        IsoFileExtent[] cabinets = files.Where(f => f.Path.EndsWith(".cab", StringComparison.OrdinalIgnoreCase) &&
            (f.Flags & 4) == 0 && f.LogicalLength is >= 36 and <= uint.MaxValue).ToArray();
        if (cabinets.Length == 0) return;
        string? decoder = CabinetSourceRecovery.FindDecoder();
        if (decoder is null)
        {
            progress?.Report(new SkeletonSourceScanProgress(0, 0, 0, 0,
                "Installer cabinet recovery skipped: install 7-Zip or set DUMPTOOLBOX_7ZIP_DIR."));
            return;
        }
        foreach (IsoFileExtent cabinet in cabinets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var missing = Missing();
            if (missing.Length == 0) break;
            var expected = missing.GroupBy(e => e.DataLength).ToDictionary(g => g.Key,
                g => g.Select(e => e.Sha1!).ToHashSet(StringComparer.OrdinalIgnoreCase));
            try
            {
                progress?.Report(new SkeletonSourceScanProgress(0, cabinets.Length, 0, 0,
                    $"Checking installer cabinet for missing manifest-hashed files: {cabinet.Path}"));
                var recovered = await CabinetSourceRecovery.RecoverAsync(
                    () => new OpticalImageExtentStream(imagePath, cabinet.LogicalExtents, cabinet.LogicalLength),
                    expected, decoder, cancellationToken).ConfigureAwait(false);
                foreach (var recoveredFile in recovered)
                foreach (SkeletonContentEntry entry in missing.Where(e => e.DataLength == recoveredFile.Payload.LongLength &&
                             e.Sha1!.Equals(recoveredFile.Sha1, StringComparison.OrdinalIgnoreCase)))
                {
                    matches[entry.Path] = new SkeletonSourceMatch(entry, imagePath, recoveredFile.Sha1, false,
                        "Installer cabinet member logical SHA1", cabinet.Path + "::" + recoveredFile.MemberName,
                        SourceLength: recoveredFile.Payload.LongLength, GeneratedPayload: recoveredFile.Payload);
                    progress?.Report(new SkeletonSourceScanProgress(0, 0, 0, 0,
                        $"Recovered {entry.Path} from {cabinet.Path}::{recoveredFile.MemberName}; manifest SHA-1 matches.",
                        entry.Path, imagePath + "::" + cabinet.Path + "::" + recoveredFile.MemberName));
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or Win32Exception)
            {
                // Unsupported or damaged cabinets leave the file missing, never guessed.
                progress?.Report(new SkeletonSourceScanProgress(0, 0, 0, 0,
                    $"Installer cabinet recovery unavailable for {cabinet.Path}: {ex.Message}"));
            }
        }
    }
}
