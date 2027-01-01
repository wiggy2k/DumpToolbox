namespace DumpToolbox.Core;

public sealed partial class CdPregapScrambleService
{
    private enum Frame : byte { Keep, Zero, Msf, ScrambledZero, ScrambledMsf }

    private static Frame[] ParseMode0Layout(string? text, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var tokens = text.ToUpperInvariant().Split(new char[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || tokens.Length > count)
            throw new ArgumentException($"Specify between 1 and {count} Mode 0 pregap sectors.");
        return tokens.Select(token => token switch
        {
            "-" => Frame.Keep,
            "Z" => Frame.Zero,
            "M" => Frame.Msf,
            "SZ" => Frame.ScrambledZero,
            "SM" => Frame.ScrambledMsf,
            _ => throw new ArgumentException($"Invalid Mode 0 sector '{token}'. Use Z, M, SZ, SM or -.")
        }).ToArray();
    }

    private static void BuildMode0(Span<byte> sector, long lba, Frame mode)
    {
        CdRawSectorCodec.InitializeSector(sector, lba, 0);
        if (mode is Frame.Zero or Frame.ScrambledZero) sector.Slice(12, 3).Clear();
        if (mode is Frame.ScrambledZero or Frame.ScrambledMsf) ScrambleSectorInPlace(sector);
    }

    private static async Task<PregapScrambleOutcome?> TryRestoreMode0Async(string source, HashTarget target,
        long start, long firstLba, int count, string? layout, IProgress<string>? activity,
        List<string> messages, CancellationToken ct)
    {
        if (firstLba < 0 || firstLba + count > 100 * 60 * 75 - 150) return null;
        Frame[] specified = ParseMode0Layout(layout, count);
        if (specified.Length > 0) count = specified.Length;
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            IoBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        input.Position = start;
        byte[] buffer = new byte[IoBufferSize];
        byte[] frame = new byte[SectorSize];
        var deltas = new uint[count][];
        uint crc = 0;
        int eligible = 0;
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await input.ReadExactlyAsync(buffer.AsMemory(0, SectorSize), ct).ConfigureAwait(false);
            crc = Crc32.Compute(buffer.AsSpan(0, SectorSize), crc);
            if (specified.Length > 0 && specified[i] == Frame.Keep) continue;

            // Never reinterpret arbitrary PCM, damaged sync or a nonempty data sector.
            bool recognized = IsAllZero(buffer.AsSpan(0, SectorSize));
            uint original = Crc32.Compute(buffer.AsSpan(0, SectorSize));
            var changes = new uint[5];
            var shift = Crc32.CreateShiftOperator(target.Size - (i + 1L) * SectorSize);
            for (int mode = 1; mode <= 4; mode++)
            {
                BuildMode0(frame, firstLba + i, (Frame)mode);
                recognized |= frame.AsSpan().SequenceEqual(buffer.AsSpan(0, SectorSize));
                changes[mode] = shift.Apply(original ^ Crc32.Compute(frame));
            }
            if (!recognized)
            {
                if (specified.Length > 0) return null;
                continue;
            }
            deltas[i] = changes;
            eligible++;
        }
        if (eligible == 0) return null;
        for (long remaining = target.Size - (long)count * SectorSize; remaining > 0;)
        {
            int length = (int)Math.Min(buffer.Length, remaining);
            await input.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
            crc = Crc32.Compute(buffer.AsSpan(0, length), crc);
            remaining -= length;
        }

        Report(activity, messages, $"PREGAP SCRAMBLE: testing Mode 0 layouts at offset {start:N0} across {eligible:N0} eligible sectors.");
        string output = GetOutputPath(source, target, start);
        string candidate = output + "." + Guid.NewGuid().ToString("N") + ".partial";
        int hits = 0;
        try
        {
            foreach (Frame[] modes in Mode0Candidates(deltas, specified, crc ^ target.Crc32, ct))
            {
                ct.ThrowIfCancellationRequested();
                hits++;
                input.Position = start;
                await using (var stream = new FileStream(candidate, FileMode.Create, FileAccess.Write,
                    FileShare.None, IoBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    for (int i = 0; i < modes.Length; i++)
                    {
                        await input.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
                        if (modes[i] != Frame.Keep) BuildMode0(frame, firstLba + i, modes[i]);
                        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
                    }
                    await CopyExactlyAsync(input, stream, target.Size - (long)modes.Length * SectorSize, buffer, ct)
                        .ConfigureAwait(false);
                }
                var hashes = await new HashCalculationService().CalculateAsync(candidate,
                    new HashCalculationOptions(Md5: target.NormalizedMd5 is not null, Sha1: target.NormalizedSha1 is not null),
                    cancellationToken: ct).ConfigureAwait(false);
                if (hashes.FileLength != target.Size || hashes.Hashes["CRC32"] != target.Crc32Hex ||
                    target.NormalizedMd5 is string md5 && hashes.Hashes["MD5"] != md5 ||
                    target.NormalizedSha1 is string sha1 && hashes.Hashes["SHA-1"] != sha1)
                    continue;

                ct.ThrowIfCancellationRequested();
                File.Move(candidate, output, true);
                int scrambled = modes.Count(m => m is Frame.ScrambledZero or Frame.ScrambledMsf);
                int plain = modes.Count(m => m is Frame.Zero or Frame.Msf);
                string status = $"Track 02 at offset {start:N0} verified with {scrambled} scrambled and {plain} plain Mode 0 sectors.";
                Report(activity, messages, $"PREGAP SCRAMBLE FIXED: {status} Output: {output}");
                return new PregapScrambleOutcome(true, true, scrambled,
                    new SearchResult(target, start, true, status, hits, output), messages);
            }
            return null;
        }
        finally { File.Delete(candidate); }
    }

    private static IEnumerable<Frame[]> Mode0Candidates(uint[][] deltas, Frame[] specified,
        uint wanted, CancellationToken ct)
    {
        if (specified.Length > 0)
        {
            uint delta = 0;
            for (int i = 0; i < specified.Length; i++)
                if (specified[i] != Frame.Keep) delta ^= deltas[i][(int)specified[i]];
            if (delta == wanted) yield return specified;
            yield break;
        }

        // Each sector is independent. Screen the CRC of every short prefix before
        // creating any files. Keep is also an option for gaps within a short run.
        var indices = Enumerable.Range(0, deltas.Length).Where(i => deltas[i] is not null).ToArray();
        var modes = new Frame[deltas.Length];
        for (int length = 1; length <= Math.Min(indices.Length, 12); length++)
        {
            ct.ThrowIfCancellationRequested();
            int radix = length <= 10 ? 5 : 4;
            int combinations = 1;
            for (int j = 0; j < length; j++) combinations *= radix;
            uint delta = 0;
            for (int j = 0; j < length; j++)
            {
                int index = indices[j];
                modes[index] = radix == 5 ? Frame.Keep : Frame.Zero;
                delta ^= deltas[index][(int)modes[index]];
            }
            for (int variant = 0; variant < combinations; variant++)
            {
                if ((variant & 4095) == 0) ct.ThrowIfCancellationRequested();
                if (delta == wanted && modes[indices[length - 1]] != Frame.Keep)
                    yield return modes[..(indices[length - 1] + 1)];
                for (int j = 0; j < length; j++)
                {
                    int index = indices[j];
                    var old = modes[index];
                    bool carry = old == Frame.ScrambledMsf;
                    modes[index] = carry ? (radix == 5 ? Frame.Keep : Frame.Zero) : old + 1;
                    delta ^= deltas[index][(int)old] ^ deltas[index][(int)modes[index]];
                    if (!carry) break;
                }
            }
        }

        if (indices.Length <= 10) yield break;
        // A long uniform run can change encoding once or start after silence.
        // Limit the quadratic search to the first 450 eligible sectors.
        for (int a = 0; a <= 4; a++)
        for (int b = 1; b <= 4; b++)
        {
            if (a == b) continue;
            uint before = 0;
            int limit = Math.Min(indices.Length, 450);
            for (int split = 1; split < limit; split++)
            {
                ct.ThrowIfCancellationRequested();
                before ^= deltas[indices[split - 1]][a];
                uint delta = before;
                for (int j = split; j < limit; j++)
                {
                    delta ^= deltas[indices[j]][b];
                    if (j < 10 || delta != wanted) continue;
                    var run = new Frame[indices[j] + 1];
                    for (int i = 0; i <= j; i++) run[indices[i]] = (Frame)(i < split ? a : b);
                    yield return run;
                }
            }
        }

        // Extend all periods up to four sectors across longer pregaps.
        if (indices.Length <= 12) yield break;
        for (int period = 1; period <= 4; period++)
        for (int pattern = 0; pattern < 1 << (2 * period); pattern++)
        {
            uint delta = 0;
            for (int j = 0; j < indices.Length; j++)
            {
                if ((j & 4095) == 0) ct.ThrowIfCancellationRequested();
                int index = indices[j];
                int mode = 1 + ((pattern >> (2 * (j % period))) & 3);
                modes[index] = (Frame)mode;
                delta ^= deltas[index][mode];
                if (j >= 12 && delta == wanted) yield return modes[..(index + 1)];
            }
        }
    }
}
