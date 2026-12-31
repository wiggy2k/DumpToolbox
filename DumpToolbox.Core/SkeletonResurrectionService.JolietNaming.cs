using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Projects Joliet names to ISO9660 identifiers and groups related aliases.</summary>
public sealed partial class SkeletonResurrectionService
{
    internal static bool DotFileProjectsToPrimary(string source, string target)
    {
        source = Regex.Replace(source, @";\d+$", string.Empty);
        target = Regex.Replace(target, @";\d+$", string.Empty);
        if (source.Length < 2 || source[0] != '.' || target.Length < 2 || target[0] != '.') return false;
        string extension = new(source[1..].Take(3).Select(char.ToUpperInvariant)
            .Select(ch => ch is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' ? ch : '_').ToArray());
        return target.Equals("." + extension, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripIsoVersionForMatching(string value)
        => Regex.Replace(value.Normalize(NormalizationForm.FormC), @";\d+$", string.Empty);

    private static bool TryGetTildeAliasInfo(
        SkeletonContentEntry entry,
        out string parent,
        out string familyKey,
        out int aliasIndex,
        out string extension)
    {
        foreach (string alias in GetDicEntryAliases(entry))
        {
            string normalized = NormalizeDicRelativePath(alias);
            string leaf = StripIsoVersionForMatching(GetDicFilename(normalized));
            int dot = leaf.LastIndexOf('.');
            string stem = dot > 0 ? leaf[..dot] : leaf;
            extension = dot > 0 ? leaf[(dot + 1)..].ToUpperInvariant() : string.Empty;
            Match match = Regex.Match(stem, @"^(?<prefix>.*)~(?<index>[1-9][0-9]*)$", RegexOptions.IgnoreCase);
            if (!match.Success || !int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out aliasIndex))
                continue;

            string stablePrefix = new(match.Groups["prefix"].Value
                .Where(char.IsLetterOrDigit)
                .Select(char.ToUpperInvariant)
                .ToArray());
            if (stablePrefix.Length > 5)
                stablePrefix = stablePrefix[..5];
            if (stablePrefix.Length < 2)
                continue;

            parent = GetDicParentPath(normalized).ToUpperInvariant();
            familyKey = stablePrefix;
            return true;
        }

        parent = string.Empty;
        familyKey = string.Empty;
        aliasIndex = 0;
        extension = string.Empty;
        return false;
    }

    private static bool SourceMatchesAliasFamily(string sourceFilename, string familyKey, string extension)
    {
        string leaf = StripIsoVersionForMatching(sourceFilename);
        int dot = leaf.LastIndexOf('.');
        string stem = dot > 0 ? leaf[..dot] : leaf;
        string sourceExtension = dot > 0 ? leaf[(dot + 1)..] : string.Empty;
        if (!sourceExtension.Equals(extension, StringComparison.OrdinalIgnoreCase))
            return false;

        string normalizedStem = new(stem.Normalize(NormalizationForm.FormD)
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());
        return normalizedStem.StartsWith(familyKey, StringComparison.OrdinalIgnoreCase);
    }

    private static bool WindowsHashed83PathProjectsToTarget(string sourceRelativePath, string targetRelativePath)
    {
        string[] source = NormalizeDicRelativePath(sourceRelativePath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] target = NormalizeDicRelativePath(targetRelativePath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (source.Length != target.Length)
            return false;

        bool checksumAlias = false;
        for (int i = 0; i < source.Length; i++)
        {
            bool isFile = i == source.Length - 1;
            string targetComponent = StripIsoVersionForMatching(target[i]);
            if (JolietComponentProjectsToIsoComponent(source[i], targetComponent, isFile))
                continue;
            if (WindowsHashed83Leaf(source[i]).Equals(targetComponent, StringComparison.OrdinalIgnoreCase))
            {
                checksumAlias = true;
                continue;
            }
            return false;
        }
        return checksumAlias;
    }

    internal static (bool LiteralSpacePrefix, bool AllowShortPrefix) HexOrdinalWriterPolicy(IsoMasteringIdentity identity)
    {
        string app = identity.ApplicationId.Trim();
        // RecordNow DX and MAX share the evidenced build's alias formatter
        // across vendor branding. Every path still proves its actual sibling
        // ordinal; the product marker alone never proves a source identity.
        bool literal = Regex.IsMatch(app, @"^PRIMO(?:SDK|DVD|CD)\s+\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            RecordNowBuildMatches(identity, "4.5.000");
        return (literal, RecordNowBuildMatches(identity, "4.60.000"));
    }

    internal static bool RecordNowBuildMatches(IsoMasteringIdentity identity, string build)
        => Regex.IsMatch(identity.ApplicationId.Trim(), @"^[A-Z0-9]+ RECORDNOW (?:DX|MAX) - BUILD " + Regex.Escape(build) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool Prefix3HexOrdinalPathProjectsToTarget(string sourceRoot, string sourceRelativePath, string targetRelativePath,
        bool primoLiteralPrefix = false, bool allowShortPrefix = false)
    {
        string normalizedSource = NormalizeDicRelativePath(sourceRelativePath);
        string[] source = normalizedSource.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] target = NormalizeDicRelativePath(targetRelativePath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (source.Length != target.Length)
            return false;

        string currentSourceParent = string.Empty;
        bool ordinalAlias = false;
        for (int i = 0; i < source.Length; i++)
        {
            bool isFile = i == source.Length - 1;
            string targetComponent = StripIsoVersionForMatching(target[i]);
            // The broad payload projection recognizes this alias shape without
            // proving its counter. Identity evidence must check the actual sibling
            // ordinal, including directories, instead of accepting that shortcut.
            bool counterAlias = Regex.IsMatch(targetComponent, @"^[A-Z0-9_]{0,3}_[0-9A-F]{4}(?:\.[^.]+)?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                !source[i].Equals(targetComponent, StringComparison.OrdinalIgnoreCase);
            if (!counterAlias && JolietComponentProjectsToIsoComponent(source[i], targetComponent, isFile))
            {
                currentSourceParent = currentSourceParent.Length == 0 ? source[i] : currentSourceParent + "/" + source[i];
                continue;
            }
            if (counterAlias) ordinalAlias = true;

            string parentFull = currentSourceParent.Length == 0
                ? sourceRoot
                : Path.Combine(sourceRoot, currentSourceParent.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(parentFull))
                return false;

            string[] siblings;
            try
            {
                siblings = Directory.EnumerateFileSystemEntries(parentFull)
                    .Select(Path.GetFileName)
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Select(name => name!)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(name => name, StringComparer.Ordinal)
                    .ToArray();
            }
            catch
            {
                return false;
            }

            int index = Array.FindIndex(siblings, name => name.Equals(source[i], StringComparison.OrdinalIgnoreCase));
            int ordinal = index + 1;
            // The prefix width is visible in the native identifier; it is not
            // guessed from a target image. Only the proven RecordNow build
            // enables a two-character prefix. Other writers retain width three.
            int width = allowShortPrefix && Regex.IsMatch(targetComponent, @"^[A-Z0-9_]{2}_[0-9A-F]{4}(?:\.[^.]+)?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? 2 : 3;
            if (index < 0 || !Prefix3HexOrdinalLeaf(source[i], ordinal, primoLiteralPrefix, width).Equals(targetComponent, StringComparison.OrdinalIgnoreCase))
                return false;

            currentSourceParent = currentSourceParent.Length == 0 ? source[i] : currentSourceParent + "/" + source[i];
        }
        return ordinalAlias;
    }

    private static string Prefix3HexOrdinalLeaf(string sourceFilename, int ordinal, bool primoLiteralPrefix = false, int prefixLength = 3)
    {
        string leaf = StripIsoVersionForMatching(sourceFilename);
        int dot = leaf.LastIndexOf('.');
        string stem = dot >= 0 ? leaf[..dot] : leaf;
        string extension = dot >= 0 ? leaf[(dot + 1)..] : string.Empty;
        string folded = new(stem.Normalize(NormalizationForm.FormD)
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            .Select(char.ToUpperInvariant)
            .Where(ch => (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_')
            .Take(prefixLength)
            .ToArray());
        if (primoLiteralPrefix && stem.Take(prefixLength).Contains(' '))
        {
            // Primo's source-tree position includes both files and directories.
            // Its literal three-character prefix preserves underscores and uses
            // '0' for an ASCII space, rather than removing the space first.
            string literal = new(stem.Take(prefixLength).Select(c => c == ' ' ? '0' : char.ToUpperInvariant(c)).ToArray());
            if (literal.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')) folded = literal;
        }
        if (folded.Length == 0 && stem.Length > 0)
            return string.Empty;
        string targetStem = $"{folded}_{ordinal:X4}";
        string targetExt = new(extension.ToUpperInvariant().Take(3).ToArray());
        return targetExt.Length == 0 ? targetStem : targetStem + "." + targetExt;
    }

    private static string WindowsHashed83Leaf(string sourceFilename)
    {
        string name = StripIsoVersionForMatching(sourceFilename);
        int dot = name.LastIndexOf('.');
        string baseName = dot >= 0 ? name[..dot] : name;
        string extension = dot >= 0 ? name[(dot + 1)..] : string.Empty;

        static bool IsShortIllegal(char ch)
            => ch < 128 && "*?<>|\"+=,;[]:/\\".Contains(ch);

        string legalBase = new(baseName
            .Where(ch => ch > ' ' && ch != '.')
            .Select(ch => IsShortIllegal(ch) ? '_' : char.ToUpperInvariant(ch))
            .Take(6)
            .ToArray());
        if (legalBase.Length < 2)
            legalBase = legalBase.PadRight(2, '_');

        ushort checksum = Windows83Checksum(name);
        var hex = new StringBuilder(4);
        ushort value = checksum;
        for (int i = 0; i < 4; i++)
        {
            int nibble = value & 0xF;
            hex.Append((char)(nibble > 9 ? 'A' + nibble - 10 : '0' + nibble));
            value >>= 4;
        }

        string ext = new(extension
            .Where(ch => ch > ' ' && ch != '.')
            .Select(ch => IsShortIllegal(ch) ? '_' : char.ToUpperInvariant(ch))
            .Take(3)
            .ToArray());
        string result = legalBase[..2] + hex + "~1";
        return ext.Length == 0 ? result : result + "." + ext;
    }

    private static ushort Windows83Checksum(string name)
    {
        if (name.Length == 0) return 0;
        if (name.Length == 1) return name[0];
        unchecked
        {
            ushort hash = (ushort)((name[0] << 8) + name[1]);
            if (name.Length == 2) return hash;
            ushort saved = hash;
            int length = 2;
            while (length < name.Length)
            {
                int index = length;
                hash = (ushort)((hash << 7) + name[index]);
                hash = (ushort)((saved >> 1) + (hash << 8));
                if (length + 1 < name.Length)
                    hash = (ushort)(hash + name[index + 1]);
                saved = hash;
                length += 2;
            }
            return hash;
        }
    }

    private static bool SkeletonHasJolietDescriptor(SkeletonInspectionResult inspection)
    {
        try
        {
            using var stream = new FileStream(inspection.EffectiveSkeletonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            for (int descriptor = 16; descriptor < 32; descriptor++)
            {
                long physicalLba = inspection.BaseLba + descriptor;
                byte[] payload = new byte[CookedSectorSize];
                if (inspection.ImageKind == SkeletonImageKind.Cooked2048)
                {
                    long offset = checked(physicalLba * CookedSectorSize);
                    if (offset < 0 || offset + CookedSectorSize > stream.Length)
                        return false;
                    stream.Position = offset;
                    stream.ReadExactly(payload);
                }
                else
                {
                    long offset = checked(physicalLba * RawSectorSize);
                    if (offset < 0 || offset + RawSectorSize > stream.Length)
                        return false;
                    stream.Position = offset;
                    byte[] raw = new byte[RawSectorSize];
                    stream.ReadExactly(raw);
                    int userOffset = raw[15] == 2 ? 24 : 16;
                    Buffer.BlockCopy(raw, userOffset, payload, 0, CookedSectorSize);
                }

                if (payload.Length < 91 || !payload.AsSpan(1, 5).SequenceEqual("CD001"u8))
                    continue;
                if (payload[0] == 255)
                    break;
                if (payload[0] == 2 && payload[88] == 0x25 && payload[89] == 0x2F &&
                    (payload[90] == 0x40 || payload[90] == 0x43 || payload[90] == 0x45))
                    return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static string GetDicFilename(string path)
    {
        string normalized = NormalizeDicRelativePath(path);
        int slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized[(slash + 1)..] : normalized;
    }

    private static string GetDicParentPath(string path)
    {
        string normalized = NormalizeDicRelativePath(path);
        int slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized[..slash] : string.Empty;
    }

    private static bool JolietParentProjectsToIsoParent(string jolietParentPath, string isoParentPath)
    {
        string[] joliet = NormalizeDicRelativePath(jolietParentPath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] iso = NormalizeDicRelativePath(isoParentPath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (joliet.Length != iso.Length)
            return false;

        for (int i = 0; i < joliet.Length; i++)
        {
            if (!JolietComponentProjectsToIsoComponent(joliet[i], iso[i], false))
                return false;
        }

        return true;
    }


    private static string[] GetDicEntryAliases(SkeletonContentEntry entry)
    {
        IEnumerable<string> aliases = (entry.PathAliases ?? Array.Empty<string>())
            .Append(entry.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path));

        return aliases
            .Select(path => "/" + NormalizeDicRelativePath(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string NormalizeDicRelativePath(string path)
    {
        string value = DiscExtractionHostNames.DecodePath(path.Normalize(NormalizationForm.FormC).Replace('\\', '/').Trim().TrimStart('/'));
        while (value.Contains("//", StringComparison.Ordinal))
            value = value.Replace("//", "/", StringComparison.Ordinal);
        return value;
    }


    private static bool SourceTimestampMatchesDicRecordingTime(FileInfo source, DateTimeOffset dicTime)
    {
        // ISO9660 directory timestamps carry one-second resolution plus an explicit
        // GMT offset. Extracted files may preserve that instant as UTC/local file time,
        // or some tools may preserve the displayed wall-clock value while dropping the
        // ISO offset. Accept either representation, but only as a secondary discriminator
        // after path projection and exact size have already matched.
        DateTime utc = source.LastWriteTimeUtc;
        DateTimeOffset sourceUtc = new(utc, TimeSpan.Zero);
        if (Math.Abs((sourceUtc - dicTime.ToUniversalTime()).TotalSeconds) < 1.0)
            return true;

        DateTime sourceLocal = source.LastWriteTime;
        DateTime dicWallClock = dicTime.DateTime;
        return Math.Abs((sourceLocal - dicWallClock).TotalSeconds) < 1.0;
    }

    internal static bool DonorJolietPathProjectsToIsoPath(string jolietRelativePath, string isoRelativePath)
        => JolietPathProjectsToIsoPath(jolietRelativePath, isoRelativePath, null);

    internal static bool DonorJolietPathProjectsToIsoPath(string jolietRelativePath, string isoRelativePath, JolietNamingProfile? profile)
        => JolietPathProjectsToIsoPath(jolietRelativePath, isoRelativePath, profile);

    internal static bool DonorJolietPathProjectsToIsoPath(
        string jolietRelativePath,
        string isoRelativePath,
        JolietNamingProfile? profile,
        bool allowOpaqueTildeAlias)
        => JolietPathProjectsToIsoPath(
            jolietRelativePath,
            isoRelativePath,
            profile,
            terminalIsFile: true,
            allowOpaqueTildeAlias: allowOpaqueTildeAlias);

    internal static bool DonorJolietPathMatchesIsoCollisionAlias(string jolietRelativePath, string isoRelativePath, bool allowFirstMember = false)
        => JolietPathMatchesIsoCollisionAlias(jolietRelativePath, isoRelativePath, allowFirstMember);

    // Compatibility for whole-image hash trials only. Hexadecimal counters are
    // allocator output: neither their value nor their order proves an identity.
    internal static bool HashTrialHexTildeLeafCompatible(string source, string primary)
    {
        source = StripIsoVersionForMatching(source);
        primary = StripIsoVersionForMatching(primary);
        if (source.IndexOfAny(['/', '\\']) >= 0 || primary.IndexOfAny(['/', '\\']) >= 0) return false;
        SplitAliasComponent(primary, true, out string stem, out string extension);
        if (stem.Length > 8) return false;
        Match alias = Regex.Match(stem, @"^(?<prefix>[\p{L}\p{Nd}_$%\-@!#&(){}^`']{1,6})~[0-9A-F]+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!alias.Success) return false;
        string numeric = alias.Groups["prefix"].Value + "~1" + (extension.Length == 0 ? "" : "." + extension);
        return JolietNameProjection.MatchesNumericShortAlias(source, numeric, true);
    }

    internal static bool EvidenceJolietPathProjectsToIsoPath(
        string jolietRelativePath,
        string isoRelativePath,
        bool terminalIsDirectory,
        JolietNamingProfile? profile)
        => JolietPathProjectsToIsoPath(jolietRelativePath, isoRelativePath, profile, !terminalIsDirectory);

    internal static bool EvidenceJolietPathProjectsToIsoPath(
        string jolietRelativePath,
        string isoRelativePath,
        bool terminalIsDirectory,
        JolietNamingProfile? profile,
        bool allowOpaqueTildeAlias)
        => JolietPathProjectsToIsoPath(
            jolietRelativePath,
            isoRelativePath,
            profile,
            !terminalIsDirectory,
            allowOpaqueTildeAlias);

    private static bool JolietPathProjectsToIsoPath(string jolietRelativePath, string isoRelativePath)
        => JolietPathProjectsToIsoPath(jolietRelativePath, isoRelativePath, null);

    private static bool JolietPathProjectsToIsoPath(string jolietRelativePath, string isoRelativePath, JolietNamingProfile? profile)
        => JolietPathProjectsToIsoPath(jolietRelativePath, isoRelativePath, profile, terminalIsFile: true);

    private static bool JolietPathProjectsToIsoPath(
        string jolietRelativePath,
        string isoRelativePath,
        JolietNamingProfile? profile,
        bool terminalIsFile,
        bool allowOpaqueTildeAlias = true)
    {
        string[] joliet = NormalizeDicRelativePath(jolietRelativePath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] iso = NormalizeDicRelativePath(isoRelativePath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (joliet.Length != iso.Length || joliet.Length == 0)
            return false;

        for (int i = 0; i < joliet.Length; i++)
        {
            bool isFile = terminalIsFile && i == joliet.Length - 1;
            if (!JolietComponentProjectsToIsoComponent(
                    joliet[i], iso[i], isFile, profile, allowOpaqueTildeAlias))
                return false;
        }

        return true;
    }

    private static bool JolietPathMatchesIsoCollisionAlias(string jolietRelativePath, string isoRelativePath, bool allowFirstMember = false)
    {
        string[] joliet = NormalizeDicRelativePath(jolietRelativePath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] iso = NormalizeDicRelativePath(isoRelativePath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (joliet.Length != iso.Length || joliet.Length == 0)
            return false;

        for (int i = 0; i < joliet.Length - 1; i++)
        {
            if (!JolietComponentProjectsToIsoComponent(joliet[i], iso[i], false))
                return false;
        }

        string source = Regex.Replace(joliet[^1].Normalize(NormalizationForm.FormC), @";\d+$", string.Empty);
        string target = Regex.Replace(iso[^1].Normalize(NormalizationForm.FormC), @";\d+$", string.Empty);
        string projected = JolietNameProjection.ToIsoLevel1(source, true);

        static (string Stem, string Extension) SplitFileComponent(string value)
        {
            int dot = value.LastIndexOf('.');
            return dot > 0 && dot < value.Length - 1
                ? (value[..dot], value[(dot + 1)..])
                : (value, string.Empty);
        }

        (string projectedStem, string projectedExtension) = SplitFileComponent(projected);
        (string targetStem, string targetExtension) = SplitFileComponent(target.ToUpperInvariant());
        if (!projectedExtension.Equals(targetExtension, StringComparison.OrdinalIgnoreCase))
            return false;
        if (projectedStem.Equals(targetStem, StringComparison.OrdinalIgnoreCase))
            return false; // stronger ordinary projection handles the non-collision member

        // Nero's Level-1 collision discriminator consumes as many trailing stem
        // characters as its decimal width requires. Thus APR2007_ -> APR20072 for
        // member 2, while AUG2009_ -> AUG20010 for member 10. Test every possible
        // trailing decimal suffix and require the retained prefix to be exactly the
        // corresponding prefix of the ordinary eight-character projection. Exact
        // size and reverse uniqueness remain mandatory at the caller.
        if (projectedStem.Length == 8 && targetStem.Length == 8)
        {
            int firstTrailingDigit = targetStem.Length;
            while (firstTrailingDigit > 0 && char.IsDigit(targetStem[firstTrailingDigit - 1]))
                firstTrailingDigit--;
            for (int suffixStart = targetStem.Length - 1; suffixStart >= firstTrailingDigit; suffixStart--)
            {
                string suffix = targetStem[suffixStart..];
                if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal) || ordinal < (allowFirstMember ? 1 : 2))
                    continue;
                if (targetStem[..suffixStart].Equals(projectedStem[..suffixStart], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        int commonPrefixLength = 0;
        int comparableLength = Math.Min(projectedStem.Length, targetStem.Length);
        while (commonPrefixLength < comparableLength &&
               char.ToUpperInvariant(projectedStem[commonPrefixLength]) == char.ToUpperInvariant(targetStem[commonPrefixLength]))
        {
            commonPrefixLength++;
        }

        if (commonPrefixLength == 0 ||
            commonPrefixLength >= projectedStem.Length ||
            commonPrefixLength >= targetStem.Length)
        {
            return false;
        }

        // This family is deliberately narrow: the ordinary Level-1 projection must
        // differ from the numbered alias only where trailing underscore placeholder(s)
        // have been replaced by decimal collision discriminator digits. Comparing from
        // the first differing character avoids misreading digits that legitimately form
        // part of the base name (APR2007_, MAR2009_, etc.).
        string displacedProjection = projectedStem[commonPrefixLength..];
        string discriminator = targetStem[commonPrefixLength..];
        return displacedProjection.Length == discriminator.Length &&
               displacedProjection.All(ch => ch == '_') &&
               discriminator.All(char.IsDigit) &&
               discriminator[0] >= (allowFirstMember ? '1' : '2');
    }

    private static bool JolietComponentProjectsToIsoComponent(string jolietComponent, string isoComponent, bool isFile)
        => JolietComponentProjectsToIsoComponent(jolietComponent, isoComponent, isFile, null);

    private static bool JolietComponentProjectsToIsoComponent(
        string jolietComponent,
        string isoComponent,
        bool isFile,
        JolietNamingProfile? profile,
        bool allowOpaqueTildeAlias = true)
    {
        if (isFile && JolietNamingRuleService.ProfileAllows(profile, "Level1") && DotFileProjectsToPrimary(jolietComponent, isoComponent))
            return true;
        string source = Regex.Replace(jolietComponent.Normalize(NormalizationForm.FormC), @";\d+$", string.Empty);
        string target = Regex.Replace(isoComponent.Normalize(NormalizationForm.FormC), @";\d+$", string.Empty);
        if (isFile && target.Length > 1 && target[^1] == '.')
            target = target[..^1];

        if (source.Equals(target, StringComparison.OrdinalIgnoreCase))
            return true;

        if (JolietNamingRuleService.ProfileAllows(profile, "Level1") && JolietNameProjection.ToIsoLevel1(source, isFile)
            .Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Some level-1 masterings omit dots inside the stem before replacing
        // other punctuation and truncating to eight characters (2+2_2.1a_pl_setup
        // becomes 2_2_21A_). Preserve the final extension separator.
        if (isFile && JolietNamingRuleService.ProfileAllows(profile, "Level1"))
        {
            int extensionDot = source.LastIndexOf('.');
            if (extensionDot > 0 && source[..extensionDot].Contains('.'))
            {
                string withoutStemDots = source[..extensionDot].Replace(".", string.Empty, StringComparison.Ordinal)
                    + source[extensionDot..];
                if (JolietNameProjection.ToIsoLevel1(withoutStemDots, true)
                    .Equals(target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        // ISO9660 level 2 permits 31 characters. A dot and three-character extension leave 27 characters for
        // the Nero filename stem.
        if (JolietNamingRuleService.ProfileAllows(profile, "Level2") && JolietNameProjection.ToIsoLevel2(source, isFile, reserveExtension: false)
            .Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Some mastering applications derive the primary ISO9660 identifier from the Joliet/user-visible name
        // by eliding punctuation instead of replacing it with an underscore. Do not impose an 8.3 limit here:
        // DIC can log primary ISO9660 names produced under less restrictive interchange levels. The caller
        // still requires exact byte length and bidirectional uniqueness, so this alternate spelling cannot by
        // itself select an ambiguous record.
        if (JolietNamingRuleService.ProfileAllows(profile, "PunctuationElision") && JolietNameProjection.ElidePunctuation(source, isFile)
            .Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Some level-1 masters remove separators before applying the 8.3
        // limit. Exact size and reverse uniqueness still belong to the caller.
        if (JolietNamingRuleService.ProfileAllows(profile, "PunctuationElision") &&
            JolietNamingRuleService.ProfileAllows(profile, "Level1") &&
            JolietNameProjection.ToIsoLevel1(JolietNameProjection.ElidePunctuation(source, isFile), isFile)
                .Equals(target, StringComparison.OrdinalIgnoreCase))
            return true;

        // Compare alphanumeric projections symmetrically because either namespace can retain underscores.
        // Require complete path compatibility, exact size and reverse uniqueness.
        if (JolietNamingRuleService.ProfileAllows(profile, "SeparatorInsensitive") && JolietNameProjection.RemoveSeparators(source, isFile)
            .Equals(JolietNameProjection.RemoveSeparators(target, isFile), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // FinalBuilder, CeQuadrat/WinOnCD and Roxio Burn Engine can assign an
        // opaque six-character token followed by '~x'. The token is not derivable
        // from the display name, so this deliberately requires an explicit
        // mastering profile. Complete-path, exact-size and reverse-uniqueness
        // checks remain mandatory at the caller.
        if (allowOpaqueTildeAlias &&
            JolietNamingRuleService.ProfileExplicitlyAllows(profile, "OpaqueTildeAlias") &&
            JolietComponentMatchesOpaqueTildeAlias(source, target, isFile))
        {
            return true;
        }

        // Prassi/Primo and RecordNow use a three-character name prefix plus a
        // four-digit hexadecimal ordinal (for example UBI_000A). As with opaque
        // aliases, accept this only for a formatter profile that opts in.
        if (JolietNamingRuleService.ProfileExplicitlyAllows(profile, "HexOrdinalAlias") &&
            JolietComponentMatchesHexOrdinalAlias(source, target, isFile))
        {
            return true;
        }

        // Some ISO authoring tools expose a DOS-style numeric short alias in the
        // primary tree while retaining the long display name in Joliet, e.g.
        // "Desktop Theme" -> "DESKTO~1". The numeric suffix is collision-dependent,
        // so do not predict ~1/~2. Merely recognise the alias shape and prefix; the
        // caller's complete-path, exact-size and reverse-uniqueness checks decide
        // whether the association is safe.
        return JolietNamingRuleService.ProfileAllows(profile, "NumericAlias") && JolietNameProjection.MatchesNumericShortAlias(source, target, isFile);
    }

    private static bool JolietComponentMatchesOpaqueTildeAlias(string source, string target, bool isFile)
    {
        SplitAliasComponent(source, isFile, out _, out string sourceExtension);
        SplitAliasComponent(target, isFile, out string targetStem, out string targetExtension);
        if (!Regex.IsMatch(
                targetStem,
                @"^[A-Z0-9_$%\-@!#&(){}^`']{1,6}~[A-Z0-9]$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return false;
        }

        return !isFile || AliasExtensionsCompatible(sourceExtension, targetExtension);
    }

    private static bool JolietComponentMatchesHexOrdinalAlias(string source, string target, bool isFile)
    {
        SplitAliasComponent(source, isFile, out string sourceStem, out string sourceExtension);
        SplitAliasComponent(target, isFile, out string targetStem, out string targetExtension);
        Match match = Regex.Match(
            targetStem,
            @"^(?<prefix>[A-Z0-9_]{1,3})_[0-9A-F]{4}$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
            return false;

        string foldedSource = new(sourceStem.Normalize(NormalizationForm.FormD)
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            .Select(char.ToUpperInvariant)
            .Where(ch => char.IsLetterOrDigit(ch) || ch == '_')
            .ToArray());
        string prefix = match.Groups["prefix"].Value;
        // Some Primo writers keep the original three-character prefix and
        // encode an ASCII space as '0'. Derive it from the source characters;
        // do not remove spaces before taking the prefix.
        // The explicit formatter opt-in, extension, path, size and reverse
        // uniqueness requirements still apply at the matching call sites.
        string spacedPrefix = new(sourceStem.Take(3).Select(ch => ch == ' ' ? '0' : char.ToUpperInvariant(ch)).ToArray());
        bool spaceEncoded = sourceStem.Take(3).Contains(' ') &&
                            spacedPrefix.Equals(prefix, StringComparison.OrdinalIgnoreCase);
        if (!foldedSource.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !spaceEncoded)
            return false;

        return !isFile || AliasExtensionsCompatible(sourceExtension, targetExtension);
    }

    private static void SplitAliasComponent(
        string value,
        bool isFile,
        out string stem,
        out string extension)
    {
        stem = value;
        extension = string.Empty;
        if (!isFile)
            return;

        int dot = value.LastIndexOf('.');
        if (dot <= 0 || dot >= value.Length - 1)
            return;
        stem = value[..dot];
        extension = value[(dot + 1)..];
    }

    private static bool AliasExtensionsCompatible(string sourceExtension, string targetExtension)
    {
        static string Fold(string value) => new(value.Normalize(NormalizationForm.FormD)
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            .Select(char.ToUpperInvariant)
            .Where(ch => (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_')
            .ToArray());

        string source = Fold(sourceExtension);
        string target = Fold(targetExtension);
        if (target.Length == 0)
            return source.Length == 0;
        string expected = source.Length <= 3 ? source : source[..3];
        return expected.Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetNumericShortAliasFamilyParts(
        SkeletonContentEntry entry,
        out string parent,
        out string prefix,
        out string extension)
    {
        foreach (string alias in GetDicEntryAliases(entry))
        {
            string normalized = NormalizeDicRelativePath(alias);
            string file = GetDicFilename(normalized);
            int dot = file.LastIndexOf('.');
            string stem = dot > 0 ? file[..dot] : file;
            Match match = Regex.Match(stem, @"^(?<prefix>[A-Z0-9_]{1,6})(?:~|_)[1-9][0-9]*$", RegexOptions.IgnoreCase);
            if (!match.Success)
                continue;

            parent = GetDicParentPath(normalized).ToUpperInvariant();
            prefix = match.Groups["prefix"].Value.ToUpperInvariant();
            extension = dot > 0 ? file[(dot + 1)..].ToUpperInvariant() : string.Empty;
            return true;
        }

        parent = string.Empty;
        prefix = string.Empty;
        extension = string.Empty;
        return false;
    }

    private static bool NumericAliasPrefixesCompatible(string left, string right)
    {
        string a = left.Replace("_", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        string b = right.Replace("_", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        return a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
    }

    private static bool EntryBelongsToNumericShortAliasFamily(
        SkeletonContentEntry entry,
        string familyParent,
        string familyPrefix,
        string familyExtension,
        bool allowPlainFirstMember = true)
    {
        foreach (string alias in GetDicEntryAliases(entry))
        {
            string normalized = NormalizeDicRelativePath(alias);
            if (!GetDicParentPath(normalized).Equals(familyParent, StringComparison.OrdinalIgnoreCase))
                continue;

            string file = GetDicFilename(normalized);
            int dot = file.LastIndexOf('.');
            string stem = dot > 0 ? file[..dot] : file;
            string extension = dot > 0 ? file[(dot + 1)..].ToUpperInvariant() : string.Empty;
            if (!extension.Equals(familyExtension, StringComparison.OrdinalIgnoreCase))
                continue;

            Match numeric = Regex.Match(stem, @"^(?<prefix>[A-Z0-9_]{1,6})(?:~|_)[1-9][0-9]*$", RegexOptions.IgnoreCase);
            if (numeric.Success)
                return NumericAliasPrefixesCompatible(numeric.Groups["prefix"].Value, familyPrefix);

            // An unsuffixed first member can belong to an unresolved collision family. A matching prefix alone
            // cannot make an ordinary filename an ordinal anchor.
            if (!allowPlainFirstMember)
                continue;

            string plain = Regex.Replace(stem.ToUpperInvariant(), @"[^A-Z0-9_]", string.Empty);
            return NumericAliasPrefixesCompatible(plain, familyPrefix);
        }

        return false;
    }

    private static bool JolietSourceBelongsToNumericShortAliasFamily(
        string sourceFile,
        string familyPrefix,
        string familyExtension)
    {
        string syntheticTarget = familyPrefix + "~1";
        if (familyExtension.Length > 0)
            syntheticTarget += "." + familyExtension;
        return JolietNameProjection.MatchesNumericShortAlias(sourceFile, syntheticTarget, true);
    }

    private static string DicPathSizeKey(string relativePath, long size) => $"{size}:{NormalizeDicRelativePath(relativePath)}";

}

