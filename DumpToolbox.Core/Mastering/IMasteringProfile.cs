namespace DumpToolbox.Core.Mastering;

public enum JolietRecordOrdering
{
    PreservePrimaryRecordOrder,
    CaseSensitiveUcs2Identifier,
    CaseInsensitiveUcs2Identifier,
    AccentFoldedCaseSensitiveIdentifier,
    CompatibilityCaseInsensitiveIdentifier,
    CompatibilityFilenameCaseInsensitiveIdentifier,
    LittleEndianUcs2ByteOrder,
    LowercaseFoldedUcs2Identifier,
    PrimaryOrderWithSortedExtensions,
    ShiftJisByteOrder,
    DirectoriesFirstLowercaseFoldedUcs2Identifier,
    CaseSensitiveFilenameStemIdentifier,
    CaseInsensitiveShiftJisByteOrder
}

public enum JolietPathTableOrdering
{
    PreservePrimaryDirectoryOrder,
    CaseSensitiveUcs2Identifier,
    CaseInsensitiveUcs2Identifier,
    LittleEndianUcs2ByteOrder,
    LowercaseFoldedUcs2Identifier,
    ShiftJisByteOrder,
    PreservePrimaryRecordDirectoryOrder
}

/// <summary>
/// A formatter/mastering profile exposes policy only.  It must not write sectors
/// or mutate filesystem structures directly.
/// </summary>
public interface IMasteringProfile
{
    string Name { get; }
    IReadOnlyList<string> MatchedRules { get; }
    JolietRecordOrdering JolietRecordOrdering { get; }
    JolietPathTableOrdering JolietPathTableOrdering { get; }
    byte? SupplementaryRootXaFileNumber { get; }
}
