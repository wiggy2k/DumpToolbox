namespace DumpToolbox.Core;

public sealed partial class DicRawErrorRecoveryService
{
    // A cooked projection retains the bytes read from the payload, including
    // any CD line scrambling. Decode that fixed format only while calculating
    // parity, then put the supplied payload back unchanged. This requires a
    // complete track source and a logged, scrambled MSF at the terminal fault.
    private IEnumerable<IReadOnlyList<ImageBytePatch>> PreviewTerminalScrambleTransitions(
        SkeletonInspectionResult i, string image, CancellationToken token)
    {
        if (!SourceCoversTrackPayload || i.SectorCount < 2 ||
            i.DicUnresolvedEccEdcMismatchLbas is not { Count: > 0 and <= 4 } faults) yield break;
        long last = i.BaseLba + i.SectorCount - 1, previous = last - 1;
        bool Protected(long lba) => i.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
            i.DicExactMainInfoLbas?.Contains(lba) == true || i.DicExactZeroSectorLbas?.Contains(lba) == true ||
            i.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true;
        if (!faults.Contains(previous) || !faults.Contains(last) || Protected(previous) || Protected(last) ||
            i.DicRawHeaderOverrides?.TryGetValue(last, out var header) != true || header is not { Length: 3 or 4 }) yield break;
        var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
        var first = new byte[2352]; var terminal = new byte[2352];
        long offset = (previous - i.BaseLba) * 2352;
        using (var input = File.OpenRead(image))
        {
            if (offset < 0 || offset + 4704 > input.Length) yield break;
            input.Position = offset; input.ReadExactly(first); input.ReadExactly(terminal);
        }
        if ((first[15] & 3) != 1 || (terminal[15] & 3) != 1 ||
            !first.AsSpan(0, 12).SequenceEqual(CdRawSectorCodec.SyncPattern) ||
            !terminal.AsSpan(0, 12).SequenceEqual(CdRawSectorCodec.SyncPattern)) yield break;
        var decoded = terminal.AsSpan(16, 2048).ToArray();
        for (int n = 0; n < decoded.Length; n++) decoded[n] ^= mask[16 + n];
        var replacement = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(last, decoded, replacement);
        CdPregapScrambleService.ScrambleSectorInPlace(replacement);
        // Native EccEdc's mismatch branch can omit upper Mode-byte flags, but
        // its exact three MSF bytes must corroborate this framing candidate.
        if (!replacement.AsSpan(12, 3).SequenceEqual(header.AsSpan(0, 3)) ||
            header.Length == 4 && header[3] != 1 && header[3] != replacement[15] ||
            !replacement.AsSpan(16, 2048).SequenceEqual(terminal.AsSpan(16, 2048))) yield break;
        var tail = new ImageBytePatch(offset + 2352, terminal, replacement);
        for (int start = 2248; start <= 2352; start++)
        {
            token.ThrowIfCancellationRequested(); var changed = first.ToArray();
            for (int n = start; n < 2352; n++) changed[n] ^= mask[n];
            yield return [new(offset, first, changed), tail];
        }
    }
}
