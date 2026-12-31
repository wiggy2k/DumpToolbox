namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    // Optional hash-verified scope of an existing recipe. The old unfiltered
    // candidate remains available; zero-XA alone is not a payload guarantee.
    private static IReadOnlyList<ImageBytePatch> RetainNativeZeroXaEofSlack(
        SkeletonInspectionResult inspection, string imagePath, IReadOnlyList<ImageBytePatch> patches,
        CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.ImageKind != SkeletonImageKind.Raw2352 || inspection.SectorSize != 2352 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            inspection.DicNativeZeroXaEofHeaders.Count == 0 || patches.Count == 0) return patches;
        var result = new List<ImageBytePatch>();
        using var input = File.OpenRead(imagePath);
        foreach (var patch in patches)
        {
            token.ThrowIfCancellationRequested(); long lba = patch.Offset / 2352;
            if (patch.Offset % 2352 != 0 || patch.Original.Length != 2352 || patch.Replacement.Length != 2352 ||
                !inspection.DicNativeZeroXaEofHeaders.TryGetValue(lba, out var header) || header.Length != 24 ||
                !patch.Original.AsSpan(0, 24).SequenceEqual(header) ||
                DicRebuildDifferenceAssessment.GetFileEndSlackOffset(inspection, lba) is not int eof ||
                eof <= 0 || eof >= 2048 ||
                !inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.IsoFileFlags & 2) == 0 &&
                    !e.ContainsMode2Form2 && e.Extents is not { Count: > 1 } &&
                    (e.Extents is { Count: 1 } xs ? xs[0].ExtentLba : e.ExtentLba) + e.DataLength / 2048 == lba) ||
                patch.Original[15] != 2 || patch.Original.AsSpan(16, 8).IndexOfAnyExcept((byte)0) >= 0 ||
                patch.Original.AsSpan(24 + eof, 2048 - eof).IndexOfAnyExcept((byte)0) >= 0 ||
                patch.Offset < 0 || patch.Offset + 2352 > input.Length)
            { result.Add(patch); continue; }
            var current = new byte[2352]; input.Position = patch.Offset; input.ReadExactly(current);
            var canonical = current.ToArray(); RebuildForm1ProtectionFields(canonical);
            if (!current.AsSpan().SequenceEqual(patch.Original) || !canonical.AsSpan().SequenceEqual(current)) result.Add(patch);
            // Otherwise retain the current frame in full, including captures,
            // live prefix, raw address and both XA copies. No bytes are invented.
        }
        return result;
    }
}
