using DumpToolbox.Core.Mastering;
namespace DumpToolbox.Core.Mastering.Profiles;

internal static class EasyCdCreatorProfileRule
{
    public static bool TryApply(MasteringEvidence evidence, MasteringProfileBuilder builder)
    {
        if (!evidence.ApplicationIdentifier.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase))
            return false;

        // These are starting hypotheses, not version-determined bytes. Native
        // captures from the same build contain different supplementary values.
        // Direct SVD evidence takes precedence; otherwise require full hashes.
        byte rootFileNumber = evidence.ApplicationIdentifier.Contains(
            "EASY CD CREATOR 4.2 (292)", StringComparison.OrdinalIgnoreCase)
            ? (byte)0x2D
            : (byte)0xCC;

        builder.AddName("Easy CD Creator");
        builder.SupplementaryRootXaFileNumber = rootFileNumber;
        // Cross-disc evidence preserves primary positions except extension order
        // within identical primary stems. Long-name aliases remain separate groups;
        // grouping by the Joliet stem would incorrectly move their records.
        builder.JolietRecordOrdering = JolietRecordOrdering.PrimaryOrderWithSortedExtensions;
        builder.JolietPathTableOrdering = JolietPathTableOrdering.PreservePrimaryDirectoryOrder;
        builder.AddRule($"Easy CD Creator initial supplementary-root XA hypothesis 0x{rootFileNumber:X2}; the unlogged value requires target verification");
        builder.AddRule("Easy CD Creator retains primary order and path-table numbering, sorting extensions within identical primary file stems");
        return true;
    }
}
