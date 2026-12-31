namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    private static int RestoreLoggedPrimaryMetadata(SkeletonInspectionResult inspection, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || !File.Exists(inspection.SkeletonPath)) return 0;
        var known = ReadFillEvidence(inspection, token);
        if (known.Count == 0) return 0;
        var primary = ReadPrimaryFilesystemProtection(inspection, token);
        var eligible = known.Where(p => primary.Contains(p.Key) && p.Key >= inspection.BaseLba &&
            p.Key - inspection.BaseLba < inspection.SectorCount).ToArray();
        if (eligible.Length == 0) return 0;
        bool raw = inspection.ImageKind == SkeletonImageKind.Raw2352;
        int stride = raw ? RawSectorSize : CookedSectorSize, restored = 0;
        using var image = new FileStream(inspection.SkeletonPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 65536);
        var sector = new byte[stride];
        foreach (var pair in eligible)
        {
            token.ThrowIfCancellationRequested();
            long position = (pair.Key - inspection.BaseLba) * stride;
            image.Position = position; image.ReadExactly(sector);
            int offset = !raw ? 0 : sector[15] == 1 ? 16 : sector[15] == 2 && (sector[18] & 32) == 0 ? 24 : -1;
            if (offset < 0) continue;
            bool changed = false;
            for (int i = 0; i < CookedSectorSize; i++)
                if (pair.Value.Known[i] && sector[offset + i] != pair.Value.Data[i])
                { sector[offset + i] = pair.Value.Data[i]; changed = true; }
            if (!changed) continue;
            if (raw)
            {
                SkeletonResurrectionService.RebuildForm1ProtectionFields(sector,
                    inspection.DicMode2Form1QFaultLbas?.Contains(pair.Key) == true);
                SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, pair.Key, sector);
            }
            image.Position = position; image.Write(sector); restored++;
        }
        return restored;
    }
}
