namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static bool HasEasyCdZeroSystemUsePaddingEvidence(IsoMasteringIdentity identity,
        int primaryDescriptorRootLength, int supplementaryDescriptorRootLength, bool descriptorXaMarker, bool descriptorPaddingMatches,
        IReadOnlyList<byte[]?> fileTails, IReadOnlyList<(byte[]? Self, byte[]? Parent)> directoryTails)
    {
        // Retained record space is not a semantic XA field. This formatter variant
        // keeps exactly fourteen zero bytes in both namespaces after clearing XA.
        // Unknown, mixed or differently sized tails retain minimal Joliet records.
        static bool Zero14(byte[]? bytes) => bytes is { Length: 14 } && bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0;
        return identity.ApplicationId.Trim().StartsWith("EASY CD CREATOR ", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(identity.SystemId.Trim('\0', ' ')) &&
            primaryDescriptorRootLength == 48 && supplementaryDescriptorRootLength == 48 && !descriptorXaMarker && descriptorPaddingMatches &&
            fileTails.Count >= 4 && fileTails.All(Zero14) && directoryTails.Count >= 2 &&
            directoryTails.All(t => Zero14(t.Self) && Zero14(t.Parent));
    }

    internal static byte[]? GetSupplementarySystemUse(byte[]? primary, bool preserveZero14Padding)
        => DicJolietZeroSystemUseScope.Retains(primary) ||
            preserveZero14Padding && primary is { Length: 14 } && primary.AsSpan().IndexOfAnyExcept((byte)0) < 0
            ? primary!.ToArray() : GetSemanticJolietSystemUse(primary);
}
