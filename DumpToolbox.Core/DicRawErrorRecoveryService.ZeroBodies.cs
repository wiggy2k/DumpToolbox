namespace DumpToolbox.Core;

public sealed partial class DicRawErrorRecoveryService
{
    /// <summary>Proposes zero-filled Mode 1 bodies at logged bad sectors. This is
    /// a hash-tested candidate, never an automatic final-sector recipe.</summary>
    public static IReadOnlyList<ImageBytePatch> PreviewLoggedZeroBodyPatches(
        SkeletonInspectionResult inspection, string imagePath, CancellationToken token = default)
    {
        var patches = new List<ImageBytePatch>();
        var errors = inspection.DicUnresolvedEccEdcMismatchLbas;
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            errors is null || errors.Count is < 1 or > 16384) return patches;
        var captured = new HashSet<long>();
        foreach (string log in (inspection.CompanionPaths ?? []).Where(path =>
                     path.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(path)))
            captured.UnionWith(ReadCaptures(log, token).Keys);
        using var input = File.OpenRead(imagePath);
        if (input.Length != checked(inspection.SectorCount * 2352)) return patches;
        foreach (long lba in errors.Order())
        {
            token.ThrowIfCancellationRequested();
            if (captured.Contains(lba) || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                inspection.DicMode1ReservedOverrides?.ContainsKey(lba) == true) continue;
            long offset = (lba - inspection.BaseLba) * 2352;
            if (offset < 0 || offset + 2352 > input.Length) continue;
            var before = new byte[2352]; input.Position = offset; input.ReadExactly(before);
            if (before[15] != 1 || before.AsSpan(16, 2048).ContainsAnyExcept((byte)0)) continue;

            // Preserve any stronger noncanonical framing/protection already present.
            // Logged raw header bytes can be retained without inventing a new header.
            byte[]? header = null;
            inspection.DicRawHeaderOverrides?.TryGetValue(lba, out header);
            var canonical = new byte[2352];
            SkeletonResurrectionService.BuildMode1Sector(lba, before.AsSpan(16, 2048), canonical, header);
            if (!before.AsSpan().SequenceEqual(canonical)) continue;
            var after = (byte[])before.Clone(); after.AsSpan(16).Clear();
            patches.Add(new(offset, before, after));
        }
        return patches;
    }
}
