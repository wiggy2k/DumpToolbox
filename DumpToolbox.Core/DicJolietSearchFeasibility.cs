namespace DumpToolbox.Core;

/// <summary>Rejects metadata-only searches with an independently proven, immutable raw Mode mismatch.</summary>
internal static class DicJolietSearchFeasibility
{
    internal static long? FindMissingBlockIndicator(SkeletonInspectionResult inspection, string image,
        IEnumerable<ImageBytePatch> rawOrFooterPatches, CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.DicBlockIndicatorLbas.Count == 0) return null;
        var patches = rawOrFooterPatches.ToArray();
        using var input = File.OpenRead(image);
        foreach (long lba in inspection.DicBlockIndicatorLbas.OrderBy(l => l))
        {
            token.ThrowIfCancellationRequested();
            long position = (lba - inspection.BaseLba) * 2352 + 15;
            if (lba < inspection.BaseLba || lba >= inspection.BaseLba + inspection.SectorCount || position >= input.Length) continue;
            // Explicit evidence remains authoritative even when it contradicts a checker classification.
            if (inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(lba) == true) continue;
            if (inspection.DicRawHeaderOverrides?.TryGetValue(lba, out var header) == true &&
                header.Length >= 4 && (header[3] & 0xe0) != 0) continue;
            input.Position = position;
            if (input.ReadByte() is not (0 or 1 or 2)) continue;
            bool supplied = patches.Any(p => position >= p.Offset && position - p.Offset < p.Replacement.Length &&
                (p.Replacement[(int)(position - p.Offset)] & 0xe0) != 0);
            if (!supplied) return lba;
        }
        return null;
    }
}
