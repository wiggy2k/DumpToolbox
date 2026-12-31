namespace DumpToolbox.Core;

public sealed partial class DicAmbiguousSourceRecoveryService
{
    internal static SkeletonInspectionResult ProtectRawContext(SkeletonInspectionResult inspection,
        IReadOnlyList<ImageBytePatch> patches)
    {
        if (patches.Count == 0) return inspection;
        var protectedLbas = new HashSet<long>(inspection.DicExactMainInfoLbas ?? new HashSet<long>());
        foreach (var patch in patches)
            for (long sector = patch.Offset / inspection.SectorSize;
                 sector <= (patch.Offset + patch.Replacement.LongLength - 1) / inspection.SectorSize; sector++)
                protectedLbas.Add(inspection.BaseLba + sector);
        // Supplementary-field searches may refine their own supplied metadata
        // sectors, but a selected raw context remains byte-exact and immutable.
        return inspection with { DicExactMainInfoLbas = protectedLbas };
    }

    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> BuildRawContexts(
        IReadOnlyList<ImageBytePatch> captures, IReadOnlyList<ImageBytePatch> zeroBodies)
    {
        var contexts = new List<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> { ("unchanged raw sectors", []) };
        // Exact captures outrank a generated body even when a caller supplies
        // overlapping ranges. Reject the whole conflicting zero-body patch.
        zeroBodies = zeroBodies.Where(patch => PatchSetsAreDisjoint([patch], captures)).ToArray();
        if (captures.Count > 0 && DicCombinedMetadata.TryCombine(captures, [], out var exact))
            contexts.Add(("complete error-log captures", exact));
        if (zeroBodies.Count > 0 && DicCombinedMetadata.TryCombine(zeroBodies, [], out var zeros))
            contexts.Add(("logged bad zero bodies", zeros));
        if (captures.Count > 0 && zeroBodies.Count > 0 &&
            DicCombinedMetadata.TryCombine(captures, zeroBodies, out var combined))
            contexts.Add(("complete captures and logged bad zero bodies", combined));
        return contexts.DistinctBy(context => DicCombinedMetadata.CandidateFingerprint(context.Patches)).ToArray();
    }

    internal static bool PatchSetsAreDisjoint(IReadOnlyList<ImageBytePatch> first, IReadOnlyList<ImageBytePatch> second)
    {
        var other = second.OrderBy(patch => patch.Offset).ToArray();
        int position = 0;
        foreach (var patch in first.OrderBy(patch => patch.Offset))
        {
            while (position < other.Length && other[position].Offset + other[position].Original.LongLength <= patch.Offset)
                position++;
            if (position < other.Length && other[position].Offset < patch.Offset + patch.Original.LongLength)
                return false;
        }
        return true;
    }
}
