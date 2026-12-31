namespace DumpToolbox.Core.Mastering.Profiles;

internal static class ImapiProfileRule
{
    public static bool TryApply(MasteringEvidence evidence, MasteringProfileBuilder builder)
    {
        if (!evidence.DataPreparerIdentifier.Contains("IMAPI ISO-9660 Formatter", StringComparison.OrdinalIgnoreCase)) return false;
        builder.AddName("Microsoft/Roxio IMAPI");
        builder.JolietRecordOrdering = JolietRecordOrdering.LittleEndianUcs2ByteOrder;
        builder.JolietPathTableOrdering = JolietPathTableOrdering.LittleEndianUcs2ByteOrder;
        builder.AddRule("IMAPI compares UTF-16 identifiers in little-endian byte order; Joliet identifiers remain encoded as big-endian UCS-2");
        return true;
    }
}
