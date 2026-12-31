namespace DumpToolbox.Core;

public sealed record ImageBytePatch(long Offset, byte[] Original, byte[] Replacement);

/// <summary>Updates a whole-image CRC using equal-length, disjoint byte replacements.</summary>
public sealed class ImageCrc32Patches(long imageLength, uint originalCrc32)
{
    private readonly Dictionary<long, Crc32.ShiftOperator> _shifts = new();
    private readonly Dictionary<ImageBytePatch, uint> _deltas = new();
    private readonly Dictionary<long, (ImageCrc32Patches Screen, Crc32.ShiftOperator Inverse)> _prefixes = new();

    /// <summary>Infers the required prefix CRC assuming the baseline suffix plus its patches is correct.
    /// The boundary follows actual metadata patches, rather than assuming a fixed sector number.
    /// This is a filter only; callers must verify the complete image with a strong hash.</summary>
    public async Task<bool> MatchesPrefixAsync(string baselinePath, uint expectedImageCrc,
        IReadOnlyList<ImageBytePatch> metadata, IReadOnlyList<ImageBytePatch> combined,
        CancellationToken cancellationToken = default)
    {
        if (metadata.Count == 0) return Calculate(combined) == expectedImageCrc;
        long boundary = metadata.Max(p => checked(p.Offset + p.Original.LongLength));
        if (boundary <= 0 || boundary > imageLength)
            throw new ArgumentException("Metadata boundary lies outside the image.", nameof(metadata));
        // A combined replacement crossing the boundary cannot be partitioned without splitting it.
        if (combined.Any(p => p.Offset < boundary && p.Offset + p.Original.LongLength > boundary))
            return Calculate(combined) == expectedImageCrc;
        if (!_prefixes.TryGetValue(boundary, out var prefix))
        {
            await using var stream = new FileStream(baselinePath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != imageLength) throw new IOException("Baseline image length changed.");
            byte[] buffer = new byte[65536];
            uint crc = 0;
            long remaining = boundary;
            while (remaining > 0)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
                if (count == 0) throw new EndOfStreamException();
                crc = Crc32.Compute(buffer.AsSpan(0, count), crc);
                remaining -= count;
            }
            prefix = (new ImageCrc32Patches(boundary, crc), Crc32.CreateInverseShiftOperator(imageLength - boundary));
            _prefixes.Add(boundary, prefix);
        }
        var suffix = combined.Where(p => p.Offset >= boundary).ToArray();
        uint suffixDelta = originalCrc32 ^ Calculate(suffix);
        uint requiredPrefix = prefix.Screen.Calculate([]) ^
            prefix.Inverse.Apply(expectedImageCrc ^ originalCrc32 ^ suffixDelta);
        uint candidatePrefix = prefix.Screen.Calculate(combined.Where(p => p.Offset < boundary).ToArray());
        return candidatePrefix == requiredPrefix;
    }

    public uint Calculate(IReadOnlyList<ImageBytePatch> patches)
    {
        uint result = originalCrc32;
        long previousEnd = 0;
        foreach (ImageBytePatch patch in patches.OrderBy(patch => patch.Offset))
        {
            long end = checked(patch.Offset + patch.Original.LongLength);
            if (patch.Offset < previousEnd || end > imageLength ||
                patch.Original.Length != patch.Replacement.Length)
                throw new ArgumentException("CRC patches must be disjoint, equal-length replacements within the image.", nameof(patches));
            previousEnd = end;
            if (_deltas.TryGetValue(patch, out uint cached)) { result ^= cached; continue; }
            uint delta = Crc32.Compute(patch.Original) ^ Crc32.Compute(patch.Replacement);
            if (delta == 0)
            {
                if (_deltas.Count < 16_000) _deltas[patch] = 0;
                continue;
            }
            long remaining = imageLength - end;
            if (!_shifts.TryGetValue(remaining, out Crc32.ShiftOperator shift))
                _shifts[remaining] = shift = Crc32.CreateShiftOperator(remaining);
            uint shifted = shift.Apply(delta);
            // Large payload patches are shared between source assignments. Cache
            // those contributions; transient metadata patches need no retention.
            if (_deltas.Count < 16_000) _deltas[patch] = shifted;
            result ^= shifted;
        }
        return result;
    }
}
