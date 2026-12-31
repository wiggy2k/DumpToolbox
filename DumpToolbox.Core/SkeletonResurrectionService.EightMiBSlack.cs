namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    // Read only from the unchanged baseline: candidate slack must never become
    // the source of another candidate. No writer/version selector is implied.
    internal static IReadOnlyList<ImageBytePatch> PreviewEightMiBSlack(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string imagePath, CancellationToken token)
    {
        var patches = new SortedDictionary<long, ImageBytePatch>();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352)) return [];
        using var stream = File.OpenRead(imagePath);
        var files = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0 &&
            !e.ContainsMode2Form2 && e.Extents is not { Count: > 1 } &&
            (e.PhysicalSectorCount <= 0 || e.PhysicalSectorCount == (e.DataLength + 2047) / 2048) &&
            (e.Extents is not { Count: 1 } || !e.Extents[0].ContainsMode2Form2 &&
                (e.Extents[0].PhysicalSectorCount <= 0 || e.Extents[0].PhysicalSectorCount == (e.DataLength + 2047) / 2048)) &&
            (!e.RequiresSource || matches.ContainsKey(e.Path))).ToArray();
        byte[] Read(long lba)
        {
            var bytes = new byte[inspection.SectorSize];
            stream.Position = checked((lba - inspection.BaseLba) * inspection.SectorSize);
            stream.ReadExactly(bytes); return bytes;
        }
        int User(byte[] bytes) => bytes.Length == 2048 ? 0 : GetRawPayloadKind(bytes) switch
        {
            RawSectorPayloadKind.Mode1 => 16,
            RawSectorPayloadKind.Mode2Form1 => 24,
            _ => -1
        };
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            if (!TryGetSimpleFinalLogicalSector(entry, out long lba, out int eof)) continue;
            long source = lba - 4096;
            if (source < inspection.BaseLba || lba >= inspection.BaseLba + inspection.SectorCount ||
                (lba - inspection.BaseLba + 1) * inspection.SectorSize > stream.Length) continue;
            if (inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true) continue;
            // Require the source suffix to consist entirely of restored logical
            // file bytes, and exclude shared destination sectors.
            long Start(SkeletonContentEntry e) => e.Extents is { Count: 1 } ? e.Extents[0].ExtentLba : e.ExtentLba;
            if (!files.Any(e => source >= Start(e) && (source - Start(e) + 1) * 2048 <= e.DataLength)) continue;
            if (inspection.Entries.Any(e => !ReferenceEquals(e, entry) && e.DataLength > 0 &&
                (e.Extents is { Count: > 0 }
                    ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                    : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) continue;
            var original = Read(lba); var sourceBytes = Read(source);
            int user = User(original), sourceUser = User(sourceBytes);
            if (user < 0 || sourceUser < 0 || original.AsSpan(user + eof, 2048 - eof).ContainsAnyExcept((byte)0)) continue;
            var replacement = (byte[])original.Clone();
            sourceBytes.AsSpan(sourceUser + eof, 2048 - eof).CopyTo(replacement.AsSpan(user + eof));
            if (replacement.AsSpan().SequenceEqual(original)) continue;
            if (replacement.Length == 2352)
            {
                RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                ApplyDicFinalSectorRecipes(inspection, lba, replacement);
            }
            if (!replacement.AsSpan(user, eof).SequenceEqual(original.AsSpan(user, eof))) continue;
            // Logged recipes may restore the original; never enqueue a no-op.
            if (!replacement.AsSpan().SequenceEqual(original))
                patches.TryAdd(lba, new((lba - inspection.BaseLba) * inspection.SectorSize, original, replacement));
        }
        return patches.Values.ToArray();
    }
}
