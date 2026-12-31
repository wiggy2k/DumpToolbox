namespace DumpToolbox.Core.Mastering;

public enum JolietNameShortening { Preserve, Limit64, Limit65 }
public enum JolietDirectoryAllocation { MasteringProfile, ContiguousPathTable, ContiguousDepthFirst, PairedSourceAncestry, ContiguousPrimaryExtentOrder, SourcePayloadMinimumTwo }

public sealed record JolietNamingVariation(
    JolietRecordOrdering RecordOrdering,
    JolietPathTableOrdering PathTableOrdering,
    bool AppendFileVersionSuffix,
    JolietNameShortening Shortening,
    bool TrimSpaces,
    byte? RootXaFileNumberOverride = null,
    bool ReserveDirectorySectorTerminator = false,
    bool AllocateDirectoriesDepthFirst = false,
    bool PreservePrimaryRootParentLength = false,
    JolietDirectoryAllocation DirectoryAllocation = JolietDirectoryAllocation.MasteringProfile,
    bool PreservePrimaryIdentifierPadding = false,
    bool RestorePrimaryTrailingDots = false,
    bool UsePrimaryIsoNames = false,
    bool AllocateDirectoriesInRecordOrder = false,
    bool PreserveSourceNullSuffix = false,
    bool AppendBlankSectorAfterExactFill = false,
    bool UseLoggedRootParentLength = false,
    bool AllocateContiguousDirectoriesInRecordOrder = false)
{
    public string DisplayName => $"{(UsePrimaryIsoNames ? "ISO9660 names in Joliet" : "matched/logged Joliet names")}; {RecordOrdering}; path table {PathTableOrdering}; " +
        $"{(AppendFileVersionSuffix ? ";1 versions" : "no versions")}; {Shortening}; " +
        $"{(TrimSpaces ? "trim spaces" : "preserve spaces")}; " +
        $"root XA {(RootXaFileNumberOverride is byte number ? number.ToString("X2") : "profile")}; " +
        $"{(ReserveDirectorySectorTerminator ? "reserve sector terminator" : "allow exact sector fill")}; " +
        $"{(AllocateDirectoriesDepthFirst || DirectoryAllocation == JolietDirectoryAllocation.ContiguousDepthFirst ? "contiguous depth-first allocation" : DirectoryAllocation == JolietDirectoryAllocation.ContiguousPathTable ? AllocateContiguousDirectoriesInRecordOrder ? "contiguous record-order allocation" : "contiguous path-table allocation" : DirectoryAllocation == JolietDirectoryAllocation.PairedSourceAncestry ? "source-anchored paired allocation" : "profile allocation")}; " +
        $"{(UseLoggedRootParentLength ? "logged primary root-parent template" : PreservePrimaryRootParentLength ? "primary root parent length" : "Joliet root parent length")}; " +
        $"{(PreservePrimaryIdentifierPadding ? "logged primary identifier padding" : "zero identifier padding")}; " +
        $"{(RestorePrimaryTrailingDots ? "restore logged literal trailing dots" : "supplied trailing dots")};";
}

public static class JolietNamingVariations
{
    /// <summary>The focused formatter candidate, tested before broader variations.
    /// Proven geometry and explicit profile settings take precedence over defaults.</summary>
    public static JolietNamingVariation PreferredCeQuadrat(
        JolietNamingProfile? profile, JolietRecordOrdering? evidencedRecordOrder = null,
        JolietPathTableOrdering? evidencedPathTableOrder = null)
        => new(evidencedRecordOrder ?? profile?.RecordOrdering ?? JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier,
            evidencedPathTableOrder ?? profile?.PathTableOrdering ?? JolietPathTableOrdering.CaseSensitiveUcs2Identifier,
            profile?.FileVersioning != JolietFileVersioning.None, JolietNameShortening.Preserve, false);

    /// <summary>Ranks hypotheses by recovered formatter policy without excluding alternatives.</summary>
    public static IReadOnlyList<JolietNamingVariation> Prioritize(
        IEnumerable<JolietNamingVariation> variations, JolietNamingProfile? profile,
        JolietRecordOrdering? evidencedRecordOrder = null,
        JolietPathTableOrdering? evidencedPathTableOrder = null)
    {
        var records = evidencedRecordOrder ?? profile?.RecordOrdering;
        var tables = evidencedPathTableOrder ?? profile?.PathTableOrdering;
        bool? versions = profile?.FileVersioning switch
        {
            JolietFileVersioning.Version1 => true,
            JolietFileVersioning.None => false,
            _ => null
        };
        int PolicyDistance(JolietNamingVariation v) =>
            (records is not null && v.RecordOrdering != records ? 1 : 0) +
            (tables is not null && v.PathTableOrdering != tables ? 1 : 0) +
            (versions is not null && v.AppendFileVersionSuffix != versions ? 1 : 0);
        int LayoutDistance(JolietNamingVariation v) =>
            (v.DirectoryAllocation != JolietDirectoryAllocation.MasteringProfile ? 1 : 0) +
            (v.RootXaFileNumberOverride is not null ? 1 : 0) +
            (v.ReserveDirectorySectorTerminator ? 1 : 0) +
            (v.PreservePrimaryRootParentLength ? 1 : 0) +
            (v.PreservePrimaryIdentifierPadding ? 1 : 0) +
            (v.RestorePrimaryTrailingDots ? 1 : 0) +
            (v.Shortening != JolietNameShortening.Preserve ? 1 : 0) + (v.TrimSpaces ? 1 : 0);
        // Stable sorting retains the complete deduplicated search space. Names and
        // geometry constraints in synthesis, then whole-image hashes, remain authoritative.
        return variations.OrderBy(PolicyDistance).ThenBy(LayoutDistance)
            .ThenBy(v => v.UsePrimaryIsoNames).ToArray();
    }
    public static IReadOnlyList<JolietNamingVariation> GetDistinctForNames(IEnumerable<(string Name, bool Directory)> names, bool includePrimaryIsoNames = false)
    {
        var observed = names.Distinct().ToArray();
        var normalized = new Dictionary<(bool Versions, JolietNameShortening Shortening, bool Trim), string>();
        string Names(JolietNamingVariation variation)
        {
            var key = (variation.AppendFileVersionSuffix, variation.Shortening, variation.TrimSpaces);
            if (!normalized.TryGetValue(key, out var value))
                normalized[key] = value = string.Join('\0', observed.Select(n => DicLogImportService.NormalizeJolietName(n.Name, n.Directory, variation)));
            return value;
        }
        return GetAll(includePrimaryIsoNames).GroupBy(v => (v.UsePrimaryIsoNames, v.RecordOrdering, v.PathTableOrdering, v.AppendFileVersionSuffix,
            v.RootXaFileNumberOverride, v.ReserveDirectorySectorTerminator, v.AllocateDirectoriesDepthFirst,
            v.DirectoryAllocation, v.PreservePrimaryRootParentLength, v.PreservePrimaryIdentifierPadding, v.RestorePrimaryTrailingDots,
            Names: Names(v)))
            .Select(g => g.First()).ToArray();
    }
    public static IReadOnlyList<JolietNamingVariation> GetAll(bool includePrimaryIsoNames = false)
        => (from primaryNames in includePrimaryIsoNames ? new[] { false, true } : new[] { false }
            // These evidence-bound axes belong to the dedicated packed recovery,
            // not the general formatting permutation API.
            from records in Enum.GetValues<JolietRecordOrdering>().Where(r => r != JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder)
            from tables in Enum.GetValues<JolietPathTableOrdering>().Where(t => t != JolietPathTableOrdering.PreservePrimaryRecordDirectoryOrder)
            from versions in new[] { true, false }
            from shortening in Enum.GetValues<JolietNameShortening>()
            from trim in new[] { false, true }
            from rootXa in new byte?[] { null, 0 }
            from terminator in new[] { false, true }
            from allocation in Enum.GetValues<JolietDirectoryAllocation>()
            from rootParent in new[] { false, true }
            from identifierPadding in new[] { false, true }
            from trailingDots in new[] { false, true }
            select new JolietNamingVariation(records, tables, versions, shortening, trim, rootXa, terminator,
                allocation == JolietDirectoryAllocation.ContiguousDepthFirst, rootParent, allocation, identifierPadding, trailingDots, primaryNames)).ToArray();
}
