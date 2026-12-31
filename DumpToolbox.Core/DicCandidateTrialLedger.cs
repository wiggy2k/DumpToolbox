using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Deduplicates byte-identical trials inside one immutable baseline run.</summary>
internal sealed class DicCandidateTrialLedger(int capacity = 32768)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    internal int Skipped { get; private set; }

    internal bool TryEnter(string protectionContext, IReadOnlyList<ImageBytePatch> patches)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] context = Encoding.UTF8.GetBytes(protectionContext);
        Span<byte> header = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(header, context.Length);
        hash.AppendData(header[..8]); hash.AppendData(context);
        foreach (var patch in patches.OrderBy(p => p.Offset))
        {
            if (patch.Original.AsSpan().SequenceEqual(patch.Replacement)) continue;
            BinaryPrimitives.WriteInt64LittleEndian(header, patch.Offset);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], patch.Original.Length);
            BinaryPrimitives.WriteInt32LittleEndian(header[12..], patch.Replacement.Length);
            hash.AppendData(header); hash.AppendData(patch.Original); hash.AppendData(patch.Replacement);
        }
        string key = Convert.ToHexString(hash.GetHashAndReset());
        if (_seen.Contains(key)) { Skipped++; return false; }
        // Reaching the memory bound disables further caching, never a trial.
        if (_seen.Count < capacity) _seen.Add(key);
        return true;
    }
}
