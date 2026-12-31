namespace DumpToolbox.Core;

public sealed partial class DicRawErrorRecoveryService
{
    private IEnumerable<IReadOnlyList<ImageBytePatch>> PreviewMode2HeaderParity(
        SkeletonInspectionResult i, string image, CancellationToken token)
    {
        if (i.DicUnresolvedEccEdcMismatchLbas is not { Count: > 0 and <= 4 } faults) yield break;
        var preservedEdc = new List<ImageBytePatch>(); var zeroEdc = new List<ImageBytePatch>();
        using (var input = File.OpenRead(image))
        {
        foreach (long lba in faults.Order())
        {
            token.ThrowIfCancellationRequested();
            if (i.DicXaSubheaderOverrides?.TryGetValue(lba, out var xa) != true || xa is not { Length: 8 } ||
                (xa[2] & 0x20) != 0 || i.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                i.DicExactMainInfoLbas?.Contains(lba) == true || i.DicExactZeroSectorLbas?.Contains(lba) == true ||
                i.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true) continue;
            long offset = (lba - i.BaseLba) * 2352;
            if (offset < 0 || offset + 2352 > input.Length) continue;
            var before = new byte[2352]; input.Position = offset; input.ReadExactly(before);
            if ((before[15] & 3) != 2 || !before.AsSpan(16, 8).SequenceEqual(xa) ||
                !before.AsSpan(0, 12).SequenceEqual(CdRawSectorCodec.SyncPattern)) continue;
            bool filePayload = i.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && !e.ContainsMode2Form2 &&
                (e.Extents is { Count: > 0 } ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                    : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048));
            // A file-only rebuild already has a zero-payload tail assumption.
            // Test its parity without asserting those bytes were captured. Only
            // the final, unallocated, logged fault qualifies; all hashes decide.
            bool zeroTailHypothesis = lba == i.BaseLba + i.SectorCount - 1 &&
                !before.AsSpan(24, 2048).ContainsAnyExcept((byte)0);
            if (!SourceCoversTrackPayload && !filePayload && !zeroTailHypothesis) continue;
            var after = before.ToArray(); CdRawSectorCodec.GenerateEcc(after, false);
            if (!after.AsSpan().SequenceEqual(before)) preservedEdc.Add(new(offset, before, after));
            after = before.ToArray(); after.AsSpan(2072, 4).Clear(); CdRawSectorCodec.GenerateEcc(after, false);
            if (!after.AsSpan().SequenceEqual(before)) zeroEdc.Add(new(offset, before, after));
        }
        }
        // Mode 2 normally excludes its header from ECC. These bounded fault
        // candidates use Mode 1's header inputs, retaining all payload/XA bytes.
        if (preservedEdc.Count > 0) yield return preservedEdc;
        if (zeroEdc.Count > 0) yield return zeroEdc;
    }
}
