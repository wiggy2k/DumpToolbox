namespace DumpToolbox.Core;

/// <summary>Replays complete logged system-area payloads into uncaptured zero assumptions.</summary>
internal static class DicLoggedSystemAreaRepetition
{
    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(
        SkeletonInspectionResult inspection, IReadOnlyList<byte[]> original, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize != 2352 || inspection.SectorCount < 16) return [];
        return Preview(inspection, original, DicLogImportService.ReadFillEvidence(inspection, token), token);
    }

    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(
        SkeletonInspectionResult inspection, IReadOnlyList<byte[]> original,
        IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> evidence, CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize != 2352 || inspection.SectorCount < 16 || original.Count < 16) return [];
        var seeds = evidence.Where(p => p.Key is 0 or 1 && p.Value.Data.Length == 2048 &&
            p.Value.Known.Length == 2048 && p.Value.Known.All(k => k) &&
            p.Value.Data.AsSpan().ContainsAnyExcept((byte)0)).OrderBy(p => p.Key).ToArray();
        var models = seeds.Select(p => (Name: $"repeat logged sector {p.Key}", Data: new[] { p.Value.Data })).ToList();
        if (seeds.Length == 2) models.Add(("alternate logged sectors 0 and 1", seeds.Select(p => p.Value.Data).ToArray()));
        var result = new List<(string, IReadOnlyList<ImageBytePatch>)>();
        foreach (var model in models)
        {
            var patches = new List<ImageBytePatch>();
            for (int lba = 0; lba < 16; lba++)
            {
                token.ThrowIfCancellationRequested();
                byte[] before = original[lba];
                if (before.Length != 2352) continue;
                int user = before[15] == 1 ? 16 : before[15] == 2 && (before[18] & 0x20) == 0 ? 24 : -1;
                if (user < 0 || before.AsSpan(user, 2048).ContainsAnyExcept((byte)0) ||
                    evidence.TryGetValue(lba, out var captured) && captured.Known.Any(k => k) ||
                    inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                    inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                    inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                    inspection.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true ||
                    inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true ||
                    inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 }
                        ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                        : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) continue;
                var after = (byte[])before.Clone();
                model.Data[lba % model.Data.Length].CopyTo(after, user);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(after,
                    inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                if (!after.AsSpan().SequenceEqual(before)) patches.Add(new(lba * 2352L, before, after));
            }
            if (patches.Count > 0) result.Add((model.Name, patches));
        }
        return result;
    }
}
