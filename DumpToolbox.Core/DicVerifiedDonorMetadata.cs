using System.Runtime.CompilerServices;

namespace DumpToolbox.Core;

/// <summary>Per-operation metadata evidence from a complete target-verified raw copy.
/// This is distinct from native-log capture evidence and is never persisted as a log.</summary>
internal static class DicVerifiedDonorMetadata
{
    private sealed record Snapshot(Dictionary<long, byte[]> Frames, Dictionary<long, byte[]> LoggedFaultFrames);
    private static readonly ConditionalWeakTable<SkeletonInspectionResult, Snapshot> Evidence = new();

    internal static void Remember(SkeletonInspectionResult inspection, string verifiedPath,
        HashCalculationResult verified, CancellationToken token)
    {
        bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) ||
            verified.Hashes.TryGetValue(key, out var actual) && actual.Equals(value, StringComparison.OrdinalIgnoreCase);
        if (inspection.SectorSize != 2352 || inspection.BaseLba != 0 ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            verified.FileLength != inspection.SectorCount * 2352 ||
            !Path.GetFullPath(verifiedPath).Equals(Path.GetFullPath(verified.FilePath), StringComparison.OrdinalIgnoreCase) ||
            !Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) ||
            !Match("SHA-1", inspection.ExpectedImageSha1)) return;
        var metadata = DicLogImportService.ReadFilesystemProtection(inspection with
            { SkeletonPath = verifiedPath, MaterializedSkeletonPath = null }, token);
        if (metadata.Count == 0 || metadata.Count > 4096) return;
        var frames = new Dictionary<long, byte[]>();
        using var file = File.OpenRead(verifiedPath);
        foreach (long lba in metadata.Order())
        {
            token.ThrowIfCancellationRequested(); if (lba < 0 || lba >= inspection.SectorCount) return;
            var frame = new byte[2352]; file.Position = lba * 2352; file.ReadExactly(frame); frames[lba] = frame;
        }
        var faults = new Dictionary<long, byte[]>();
        foreach (string log in (inspection.CompanionPaths ?? []).Where(p => p.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p)))
            foreach (var capture in DicRawErrorRecoveryService.ReadCaptures(log, token))
            {
                token.ThrowIfCancellationRequested();
                if (capture.Key < 0 || capture.Key >= inspection.SectorCount || faults.Count >= 4096) continue;
                var frame = new byte[2352]; file.Position = capture.Key * 2352; file.ReadExactly(frame);
                // Error logs can contain intermediate reads. Protect only a
                // complete capture that agrees with the whole-target proof.
                if (frame.AsSpan().SequenceEqual(capture.Value)) faults[capture.Key] = frame;
            }
        Evidence.Remove(inspection); Evidence.Add(inspection, new(frames, faults));
    }

    internal static SkeletonInspectionResult PreserveVerifiedLoggedFaults(SkeletonInspectionResult inspection,
        IProgress<string>? progress, CancellationToken token)
    {
        if (!Evidence.TryGetValue(inspection, out var snapshot) || snapshot.LoggedFaultFrames.Count == 0 || !StillMatches(inspection, token)) return inspection;
        var exact = new Dictionary<long, byte[]>();
        foreach (var capture in snapshot.LoggedFaultFrames)
        {
            if (inspection.DicExactRawSectorOverrides?.ContainsKey(capture.Key) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(capture.Key) == true && capture.Value.AsSpan().ContainsAnyExcept((byte)0) ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(capture.Key) == true && capture.Value.AsSpan(16).ContainsAnyExcept((byte)0x55)) continue;
            exact[capture.Key] = capture.Value.ToArray();
        }
        if (exact.Count == 0) return inspection;
        progress?.Report($"DIC SOURCE: Preserving {exact.Count:N0} complete error-log sector capture(s) that agree with the fully hash-verified raw source during this rebuild.");
        // Operation-local evidence only: never rewrite native logs or saved state.
        return inspection with { DicVerifiedLoggedRawSectors = exact };
    }

    internal static bool StillMatches(SkeletonInspectionResult inspection, CancellationToken token)
    {
        if (!Evidence.TryGetValue(inspection, out var snapshot) || !File.Exists(inspection.EffectiveSkeletonPath)) return false;
        using var file = File.OpenRead(inspection.EffectiveSkeletonPath);
        if (file.Length != inspection.SectorCount * 2352) return false;
        var frame = new byte[2352];
        foreach (var pair in snapshot.Frames)
        {
            token.ThrowIfCancellationRequested(); file.Position = pair.Key * 2352; file.ReadExactly(frame);
            if (!frame.AsSpan().SequenceEqual(pair.Value)) return false;
        }
        return true;
    }
}
