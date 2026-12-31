using System.Text;

namespace DumpToolbox.Core;

/// <summary>One target-verified MasterMaker guard sector before the first ordinary file.</summary>
public sealed class DicMasterMakerGuardRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var patches = Preview(inspection, imagePath, cancellationToken);
        if (patches.Count == 0) return null;
        var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline,
            new(true, 0, 0, 0, "logged MasterMaker pre-file guard", []), patches, cancellationToken);
        if (result is not null) progress?.Report("MASTERMAKER: A 01-filled guard sector before the first ordinary file matches size and every supplied target hash.");
        return result;
    }

    internal static IReadOnlyList<ImageBytePatch> Preview(SkeletonInspectionResult i, string path, CancellationToken token = default)
    {
        if (i.SourceKind != SkeletonSourceKind.DiscImageCreator || i.SectorSize != 2352 || i.BaseLba != 0 ||
            new FileInfo(path).Length != i.SectorCount * 2352) return [];
        var evidence = DicLogImportService.ReadFillEvidence(i, token);
        bool identified = evidence.Values.Any(c => c.Data.Length >= 2048 && c.Known.Length >= 2048 &&
            Enumerable.Range(0, 7).All(n => c.Known[n]) && c.Data[0] == 1 && c.Data.AsSpan(1, 5).SequenceEqual("CD001"u8) &&
            Enumerable.Range(574, 128).All(n => c.Known[n]) &&
            Encoding.ASCII.GetString(c.Data, 574, 128).Trim(' ', '\0').StartsWith("MASTERMAKER VERSION ", StringComparison.OrdinalIgnoreCase));
        if (!identified) return [];
        long first = i.Entries.Where(e => !e.IsSpecial && e.RequiresSource && e.DataLength > 0)
            .SelectMany(e => e.Extents is { Count: > 0 } ? e.Extents.Select(x => x.ExtentLba) : [e.ExtentLba])
            .DefaultIfEmpty(0u).Min();
        long lba = first - 1;
        if (lba < 18 || lba >= i.SectorCount || i.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
            i.DicExactMainInfoLbas?.Contains(lba) == true || i.DicExactZeroSectorLbas?.Contains(lba) == true ||
            i.DicFill55ExceptHeaderLbas?.Contains(lba) == true || i.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true ||
            DicLogImportService.ReadFilesystemProtection(i, token).Contains(lba)) return [];
        if (i.Entries.Any(e => e.DataLength > 0 && (e.Extents is { Count: > 0 }
            ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
            : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) return [];
        using var input = File.OpenRead(path);var before = new byte[2352];input.Position = lba * 2352;input.ReadExactly(before);
        int user = before[15] == 1 ? 16 : before[15] == 2 && (before[18] & 32) == 0 &&
            before.AsSpan(16, 4).SequenceEqual(before.AsSpan(20, 4)) ? 24 : -1;
        if (user < 0 || before.AsSpan(user, 2048).ContainsAnyExcept((byte)0)) return [];
        var after = (byte[])before.Clone();after.AsSpan(user, 2048).Fill(1);
        if (evidence.TryGetValue(lba, out var known) && Enumerable.Range(0, 2048).Any(n => known.Known[n] && known.Data[n] != 1)) return [];
        SkeletonResurrectionService.RebuildForm1ProtectionFields(after, i.DicMode2Form1QFaultLbas?.Contains(lba) == true);
        SkeletonResurrectionService.ApplyDicFinalSectorRecipes(i, lba, after);
        return [new(lba * 2352, before, after)];
    }
}
