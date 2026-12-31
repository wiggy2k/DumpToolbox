using System.Buffers;

namespace DumpToolbox.Core;

public sealed partial class EdgeRecoveryService
{
    private static async Task RepairZeroedOuterAudioEdgesAsync(
        string source, long sourceLength, IReadOnlyList<HashTarget> targets, SearchResult[] results,
        int[] audio, string outputRoot, IProgress<string>? activity, List<string> messages,
        CancellationToken cancellationToken)
    {
        if (audio.Length == 1)
        {
            int only = audio[0];
            if (results[only].Found || !TryGetSingleAudioExtent(sourceLength, targets, results, only,
                    out long start, out long length, out _) || length < targets[only].Size)
                return;
            var suffix = await TryRepairZeroedAudioEdgeAsync(source, targets[only], only, start, false,
                outputRoot, activity, messages, cancellationToken).ConfigureAwait(false);
            if (suffix is not null)
            {
                results[only] = suffix;
                return;
            }
            var prefix = await TryRepairZeroedAudioEdgeAsync(source, targets[only], only,
                start + length - targets[only].Size, true, outputRoot, activity, messages,
                cancellationToken).ConfigureAwait(false);
            if (prefix is not null)
                results[only] = prefix;
            return;
        }

        int first = audio[0], next = audio[1];
        if (!results[first].Found && next == first + 1 && results[next].Found &&
            results[next].Offset is long nextOffset && nextOffset <= sourceLength && nextOffset >= targets[first].Size)
        {
            long? lower = first == 0 ? 0 : results[first - 1].Found &&
                results[first - 1].Offset is long previousOffset
                    ? checked(previousOffset + targets[first - 1].Size) : null;
            long start = nextOffset - targets[first].Size;
            if (lower is >= 0 && start >= lower.Value)
            {
                var prefix = await TryRepairZeroedAudioEdgeAsync(source, targets[first], first, start,
                    true, outputRoot, activity, messages, cancellationToken).ConfigureAwait(false);
                if (prefix is not null)
                    results[first] = prefix;
            }
        }

        int last = audio[^1], previous = audio[^2];
        if (!results[last].Found && previous == last - 1 && results[previous].Found &&
            results[previous].Offset is long anchor)
        {
            long start = checked(anchor + targets[previous].Size);
            long? end = last == targets.Count - 1 ? sourceLength : results[last + 1].Found &&
                results[last + 1].Offset is long followingOffset ? followingOffset : null;
            if (start >= 0 && end is long limit && limit >= start && limit <= sourceLength &&
                targets[last].Size <= limit - start)
            {
                var suffix = await TryRepairZeroedAudioEdgeAsync(source, targets[last], last, start,
                    false, outputRoot, activity, messages, cancellationToken).ConfigureAwait(false);
                if (suffix is not null)
                    results[last] = suffix;
            }
        }
    }

    /// <summary>
    /// Keeps the track length and tests every byte boundary for a zeroed prefix
    /// or suffix. CRC states screen boundaries in linear time; only CRC hits
    /// are materialized, and every supplied hash must verify before acceptance.
    /// </summary>
    private static async Task<SearchResult?> TryRepairZeroedAudioEdgeAsync(
        string source, HashTarget target, int targetIndex, long extentStart, bool zeroPrefix,
        string outputRoot, IProgress<string>? activity, List<string> messages,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (target.Size <= 0 || extentStart < 0 || extentStart > input.Length || target.Size > input.Length - extentStart)
            return null;

        string name = TargetDisplayName(target, targetIndex);
        string side = zeroPrefix ? "prefix" : "suffix";
        if (target.NormalizedMd5 is null && target.NormalizedSha1 is null)
        {
            Report(activity, messages,
                $"EDGE: {name}: zero-filled {side} recovery requires a target MD5 or SHA-1 in addition to CRC32.");
            return null;
        }
        Report(activity, messages,
            $"EDGE: {name}: searching every byte boundary for a zero-filled {side}; track length stays {target.Size:N0} byte(s). Only CRC candidates are written, then checked against every supplied hash.");
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        string candidate = Path.Combine(outputRoot, $".dumptoolbox_edge_{Guid.NewGuid():N}.zeroed");
        int crcCandidates = 0;
        try
        {
            var inverse = Crc32.CreateInverseShiftOperator(target.Size);
            uint required;
            if (zeroPrefix)
            {
                // Find the initial state which would produce the target while
                // reading the original bytes. Advance it over the original
                // prefix and compare with an equally long all-zero prefix.
                input.Position = extentStart;
                uint originalCrc = 0;
                long remaining = target.Size;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(buffer.Length, remaining);
                    await input.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    originalCrc = Crc32.Compute(buffer.AsSpan(0, count), originalCrc);
                    remaining -= count;
                }
                required = uint.MaxValue ^ inverse.Apply(target.Crc32 ^ originalCrc);
            }
            else
            {
                // Reverse the target's all-zero transition once. Advancing this
                // state with zero bytes gives the required state at each split.
                required = inverse.Apply(target.Crc32 ^ uint.MaxValue);
            }

            input.Position = extentStart;
            uint actual = uint.MaxValue;
            long processed = 0;
            while (processed < target.Size)
            {
                int count = (int)Math.Min(buffer.Length, target.Size - processed);
                await input.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                for (int index = 0; index < count; index++)
                {
                    if ((index & 0xFFFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    byte value = buffer[index];
                    if (zeroPrefix)
                    {
                        required = Crc32.UpdateRawByte(required, value);
                        actual = Crc32.UpdateRawByte(actual, 0);
                    }

                    // Advancing a boundary over an existing zero produces the
                    // same file. Test only distinct, genuinely changed outputs.
                    if (value != 0 && actual == required)
                    {
                        long boundary = processed + index + (zeroPrefix ? 1 : 0);
                        crcCandidates++;
                        await WriteZeroedEdgeCandidateAsync(source, candidate, extentStart, target.Size,
                            boundary, zeroPrefix, cancellationToken).ConfigureAwait(false);
                        if (VerifyFile(candidate, target, cancellationToken, out _))
                        {
                            string output = GetRecoveredOutputPath(source, target, targetIndex, outputRoot);
                            File.Move(candidate, output, true);
                            long zeroCount = zeroPrefix ? boundary : target.Size - boundary;
                            string range = zeroPrefix
                                ? $"start to 0x{boundary:X} (exclusive)"
                                : $"0x{boundary:X} to end";
                            string message = $"EDGE FIXED: {name}: zero-filled {side}, {zeroCount:N0} byte(s), track-relative {range}; size and every supplied hash verified.";
                            Report(activity, messages, message);
                            return new(target, extentStart, true, message, crcCandidates, output);
                        }
                        TryDelete(candidate);
                    }

                    if (!zeroPrefix)
                    {
                        actual = Crc32.UpdateRawByte(actual, value);
                        required = Crc32.UpdateRawByte(required, 0);
                    }
                }
                processed += count;
            }
            Report(activity, messages,
                $"EDGE: {name}: zero-filled {side} search finished; {crcCandidates:N0} distinct CRC candidate(s), no match against every supplied hash.");
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            TryDelete(candidate);
        }
    }

    private static async Task WriteZeroedEdgeCandidateAsync(
        string source, string candidate, long extentStart, long length, long boundary,
        bool zeroPrefix, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(candidate, FileMode.Create, FileAccess.Write, FileShare.None,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (zeroPrefix)
            {
                Array.Clear(buffer);
                await WriteZerosAsync(output, boundary, buffer, cancellationToken).ConfigureAwait(false);
            }
            input.Position = extentStart + (zeroPrefix ? boundary : 0);
            long remaining = zeroPrefix ? length - boundary : boundary;
            while (remaining > 0)
            {
                int count = (int)Math.Min(buffer.Length, remaining);
                await input.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                remaining -= count;
            }
            if (!zeroPrefix)
            {
                Array.Clear(buffer);
                await WriteZerosAsync(output, length - boundary, buffer, cancellationToken).ConfigureAwait(false);
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
