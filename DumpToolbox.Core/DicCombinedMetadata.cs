namespace DumpToolbox.Core;

public static class DicCombinedMetadata
{
    public static string CandidateFingerprint(IReadOnlyList<ImageBytePatch> patches)
    {
        using var digest = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[16];
        foreach (var patch in patches.OrderBy(p => p.Offset))
        {
            if (patch.Original.AsSpan().SequenceEqual(patch.Replacement)) continue;
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(header, patch.Offset);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(header[8..], patch.Replacement.LongLength);
            digest.AppendData(header); digest.AppendData(patch.Replacement);
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    public static bool TryCombine(IReadOnlyList<ImageBytePatch> joliet, IReadOnlyList<ImageBytePatch> footer,
        out IReadOnlyList<ImageBytePatch> patches)
    {
        var combined = joliet.Concat(footer).OrderBy(p => p.Offset).ToArray();
        long end = 0;
        foreach (var patch in combined)
        {
            if (patch.Offset < end || patch.Original.Length != patch.Replacement.Length)
            {
                patches = Array.Empty<ImageBytePatch>(); return false;
            }
            end = checked(patch.Offset + patch.Original.Length);
        }
        patches = combined; return true;
    }
}
