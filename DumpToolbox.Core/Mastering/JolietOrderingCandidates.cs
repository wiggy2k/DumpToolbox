namespace DumpToolbox.Core.Mastering;

/// <summary>
/// Enumerates the deterministic Joliet directory-record orders that can be tested
/// safely against an original whole-image hash after a complete DIC rebuild.
/// </summary>
public static class JolietOrderingCandidates
{
    private static readonly JolietRecordOrdering[] PreferredOrder =
    {
        JolietRecordOrdering.CaseSensitiveUcs2Identifier,
        JolietRecordOrdering.CaseInsensitiveUcs2Identifier,
        JolietRecordOrdering.PreservePrimaryRecordOrder,
        JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier,
        JolietRecordOrdering.CompatibilityCaseInsensitiveIdentifier,
        JolietRecordOrdering.CompatibilityFilenameCaseInsensitiveIdentifier,
        JolietRecordOrdering.LittleEndianUcs2ByteOrder,
        JolietRecordOrdering.LowercaseFoldedUcs2Identifier,
        JolietRecordOrdering.PrimaryOrderWithSortedExtensions,
        JolietRecordOrdering.ShiftJisByteOrder,
        JolietRecordOrdering.DirectoriesFirstLowercaseFoldedUcs2Identifier,
        JolietRecordOrdering.CaseSensitiveFilenameStemIdentifier
    };

    public static IReadOnlyList<JolietRecordOrdering> GetAlternatives(
        JolietRecordOrdering defaultOrdering)
        => PreferredOrder.Where(ordering => ordering != defaultOrdering).ToArray();

    public static string GetDisplayName(JolietRecordOrdering ordering)
        => ordering switch
        {
            JolietRecordOrdering.CaseSensitiveFilenameStemIdentifier => "case-sensitive filename-stem ordering, primary-order ties",
            JolietRecordOrdering.DirectoriesFirstLowercaseFoldedUcs2Identifier => "directories first, lowercase-folded UCS-2 ordering",
            JolietRecordOrdering.ShiftJisByteOrder => "Shift-JIS byte ordering",
            JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder => "case-insensitive Shift-JIS byte ordering",
            JolietRecordOrdering.CaseSensitiveUcs2Identifier => "case-sensitive Joliet ordering",
            JolietRecordOrdering.CaseInsensitiveUcs2Identifier => "case-insensitive Joliet ordering",
            JolietRecordOrdering.PreservePrimaryRecordOrder => "primary ISO9660 record order",
            JolietRecordOrdering.PrimaryOrderWithSortedExtensions => "primary ISO9660 order with sorted extensions within identical primary stems",
            JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier => "accent-folded case-sensitive Joliet ordering",
            JolietRecordOrdering.CompatibilityCaseInsensitiveIdentifier => "Unicode compatibility ordering, ignoring case",
            JolietRecordOrdering.CompatibilityFilenameCaseInsensitiveIdentifier => "Unicode compatibility filename ordering, ignoring case",
            JolietRecordOrdering.LittleEndianUcs2ByteOrder => "little-endian UCS-2 byte ordering",
            JolietRecordOrdering.LowercaseFoldedUcs2Identifier => "lowercase-folded UCS-2 ordering",
            _ => ordering.ToString()
        };

    internal static IComparer<string>? GetIdentifierComparer(JolietRecordOrdering ordering)
        => ordering switch
        {
            JolietRecordOrdering.CaseSensitiveFilenameStemIdentifier => JolietNameComparers.CaseSensitiveFilenameStemIdentifier,
            JolietRecordOrdering.DirectoriesFirstLowercaseFoldedUcs2Identifier => JolietNameComparers.DirectoriesFirstLowercaseFoldedUcs2Identifier,
            JolietRecordOrdering.ShiftJisByteOrder => JolietNameComparers.ShiftJisByteOrder,
            JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder => JolietNameComparers.CaseInsensitiveShiftJisByteOrder,
            JolietRecordOrdering.CaseSensitiveUcs2Identifier => StringComparer.Ordinal,
            JolietRecordOrdering.CaseInsensitiveUcs2Identifier => StringComparer.OrdinalIgnoreCase,
            JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier => JolietNameComparers.AccentFoldedCaseSensitive,
            JolietRecordOrdering.CompatibilityCaseInsensitiveIdentifier => JolietNameComparers.CompatibilityCaseInsensitive,
            JolietRecordOrdering.CompatibilityFilenameCaseInsensitiveIdentifier => JolietNameComparers.CompatibilityFilenameCaseInsensitive,
            JolietRecordOrdering.LittleEndianUcs2ByteOrder => JolietNameComparers.LittleEndianUcs2ByteOrder,
            JolietRecordOrdering.LowercaseFoldedUcs2Identifier => JolietNameComparers.LowercaseFoldedUcs2Identifier,
            _ => null
        };

    internal static IOrderedEnumerable<T> OrderRecords<T>(IEnumerable<T> records, IComparer<string> comparer,
        Func<T, bool> isDirectory, Func<T, string> name, Func<T, int> primaryOrder)
        => records.OrderBy(item => comparer is JolietNameComparers.DirectoriesFirstIdentifierComparer && !isDirectory(item) ? 1 : 0)
            .ThenBy(name, comparer).ThenBy(primaryOrder);
}
