using System.Text;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static bool HasAplixCdWriterOrdinalOrderingEvidence(IsoMasteringIdentity identity)
        => string.IsNullOrWhiteSpace(identity.ApplicationId) &&
            System.Text.RegularExpressions.Regex.IsMatch(identity.DataPreparerId.Trim(),
                @"^CDWRITER\(TM\)\s+ISO\s+9660\s+FORMATTER\s+VERSION\s+3\.00\s+RELEASE\s+3\.20,\s*APLIX\s+CORPORATION,\s*TOKYO,\s*JAPAN$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool HasCdBridgeStableAliasOrderingEvidence(IsoMasteringIdentity identity,
        bool primaryXa, bool extendedSupplementaryRoot, bool completeMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> directories)
    {
        // A populated preparer may name the publisher, not the formatter. A caller
        // must exclude configured naming profiles before using this evidence. The
        // CD-Bridge/XA geometry and unchanged alias ordering remain mandatory.
        if (!identity.SystemId.Trim().Equals("CD-RTOS CD-BRIDGE", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(identity.ApplicationId) || !primaryXa || !extendedSupplementaryRoot)
            return false;
        return HasUnbrandedStableAliasOrderingEvidence(new("", "", ""), false, true,
            completeMapping, directories);
    }

    internal static bool HasCompatibilityFilenameOrderingEvidence(IsoMasteringIdentity identity,
        bool primaryXa, bool minimalRoot, bool completeMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> directories)
    {
        if (primaryXa || !minimalRoot || !completeMapping || directories.Count == 0 ||
            !string.IsNullOrWhiteSpace(identity.ApplicationId) || !string.IsNullOrWhiteSpace(identity.DataPreparerId)) return false;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        bool compatibilityDistinguished = false, stemDistinguished = false, encodedLiteral = false;
        bool asciiOnly = directories.SelectMany(d => d).All(r => r.Name.All(c => c < 128));
        int literalWitnesses = 0;
        try
        {
            foreach (var directory in directories)
            {
                if (directory.Any(r => r.Order < 0 || r.Order == int.MaxValue) ||
                    directory.Select(r => r.Order).Distinct().Count() != directory.Count) return false;
                var stable = new List<(int Order, string Name)>();
                foreach (var record in directory)
                {
                    if (record.PrimaryName is null || record.PrimaryName.Any(c => c > 255)) continue;
                    string primary = record.PrimaryName.Split(';')[0];
                    byte[] bytes = Encoding.Latin1.GetBytes(primary);
                    string decoded = encoding.GetString(bytes);
                    if (!encoding.GetBytes(decoded).AsSpan().SequenceEqual(bytes) ||
                        !decoded.Equals(record.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    encodedLiteral |= bytes.Any(b => b >= 128) &&
                        record.Name != record.Name.Normalize(NormalizationForm.FormKC);
                    stable.Add((record.Order, record.Name));
                    literalWitnesses++;
                }
                var names = stable.OrderBy(r => r.Order).Select(r => r.Name).ToArray();
                var comparer = Mastering.JolietNameComparers.CompatibilityFilenameCaseInsensitive;
                if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
                    !names.SequenceEqual(names.OrderBy(n => n, comparer))) return false;
                compatibilityDistinguished |= !names.SequenceEqual(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                stemDistinguished |= !names.SequenceEqual(names.OrderBy(n => n, Mastering.JolietNameComparers.CompatibilityCaseInsensitive));
            }
        }
        catch (ArgumentException) { return false; }
        // ASCII-only media can prove the filename comparator independently of
        // compatibility folding: a logged stem/extension boundary must actually
        // distinguish it from full-identifier order. Case alone is insufficient.
        return compatibilityDistinguished && stemDistinguished &&
            (encodedLiteral || asciiOnly && literalWitnesses >= 3);
    }
    internal static bool UsesSelfTimeForSupplementaryParent(IsoMasteringIdentity identity)
    {
        string app=System.Text.RegularExpressions.Regex.Replace(identity.ApplicationId.Trim(), @"\s+", " ");
        return app.Equals("STOMP RECORDNOW MAX - BUILD 4.5.000",StringComparison.OrdinalIgnoreCase) ||
            app.Equals("PRASSI PRIMODVD 2.0 - BUILD 2.0.745",StringComparison.OrdinalIgnoreCase) ||
            app.Equals("PRASSI PRIMODVD 2.0 - BUILD 2.0.753",StringComparison.OrdinalIgnoreCase) ||
            app.Equals("PRASSI PRIMODVD 2.0 - BUILD 2.0.837",StringComparison.OrdinalIgnoreCase);
    }

    internal static bool UsesPrimoDvdVersionedPackedDirectories(IsoMasteringIdentity identity)
        => System.Text.RegularExpressions.Regex.Replace(identity.ApplicationId.Trim(), @"\s+", " ")
            .Equals("PRASSI PRIMODVD 2.0 - BUILD 2.0.837", StringComparison.OrdinalIgnoreCase);

    internal static bool HasAnonymousXaPackedFingerprint(IsoMasteringIdentity identity,
        bool semanticPrimaryXa, int supplementaryRootRecordLength, bool descriptorXaMarker)
        => string.IsNullOrWhiteSpace(identity.SystemId) && string.IsNullOrWhiteSpace(identity.ApplicationId) &&
           string.IsNullOrWhiteSpace(identity.DataPreparerId) && semanticPrimaryXa &&
           supplementaryRootRecordLength == 34 && descriptorXaMarker;

    internal static bool? InferPrimaryFileVersionPolicy(IEnumerable<string?> identifiers)
    {
        var names = identifiers.ToArray();
        if (names.Length == 0 || names.Any(string.IsNullOrWhiteSpace)) return null;
        if (names.All(name => !name!.Contains(';'))) return false;
        if (names.All(name => name!.EndsWith(";1", StringComparison.Ordinal))) return true;
        return null;
    }

    internal static bool HasWinIsoRewriteFingerprint(IsoMasteringIdentity identity, ReadOnlySpan<byte> primary, ReadOnlySpan<byte> supplementary)
    {
        if (!identity.DataPreparerId.Trim().Equals("WinISO software", StringComparison.OrdinalIgnoreCase) ||
            primary.Length < 2048 || supplementary.Length < 2048 || supplementary[156] != 34 ||
            !supplementary.Slice(88, 3).SequenceEqual("%/E"u8)) return false;
        uint table = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(primary.Slice(140));
        return table > 0 && table == System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(primary.Slice(144)) &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(supplementary.Slice(140)) > 0 &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(supplementary.Slice(144)) == 0 &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(supplementary.Slice(148)) == 0 &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(supplementary.Slice(152)) == 0;
    }

    internal static bool HasUnbrandedStableAliasOrderingEvidence(IsoMasteringIdentity identity,
        bool primaryXa, bool minimalRoot, bool completeMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> directories,
        bool allowUnattributedSystemId = false, bool allowUnattributedDataPreparer = false)
    {
        if (directories.Any(d => d.Any(r => r.Order < 0 || r.Order == int.MaxValue) ||
            d.Select(r => r.Order).Distinct().Count() != d.Count)) return false;
        // Establish ASCII case policy only from aliases which retain the supplied
        // spelling. Truncations/transliterations cannot establish lexical order.
        // Non-ASCII identifiers retain the existing Unicode comparison policy;
        // decline characters whose own case mapping could change that policy.
        if (directories.SelectMany(d => d).Any(r => r.Name.Any(c => c > 127 &&
            (char.ToUpperInvariant(c) != c || char.ToLowerInvariant(c) != c)))) return false;
        var stable = directories.Select(d => (IReadOnlyList<(int Order, string Name)>)d.Where(r =>
            r.Name.All(c => c <= 127) && string.Equals(r.Name, r.PrimaryName?.Split(';')[0], StringComparison.OrdinalIgnoreCase))
            .Select(r => (r.Order, r.Name)).ToArray()).ToArray();
        // System ID may identify the publisher rather than the authoring tool.
        // Callers without a configured writer profile may use complete alias-order
        // evidence; named applications/preparers and all geometry guards still apply.
        if (allowUnattributedSystemId)
            identity = new("", identity.ApplicationId, identity.DataPreparerId);
        // A preparer can identify a person rather than the formatter. The caller
        // may allow this only after excluding configured mastering profiles;
        // complete literal-alias order still supplies the sorting evidence.
        if (allowUnattributedDataPreparer)
            identity = identity with { DataPreparerId = "" };
        return HasUnbrandedOrderingEvidence(identity, primaryXa, minimalRoot, completeMapping, stable, true);
    }
    internal static bool HasShiftJisOrderingEvidence(bool completeMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> directories)
    {
        if (!completeMapping || directories.Count == 0) return false;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        bool distinguishes = false, aliasProven = false;
        try
        {
            foreach (var directory in directories)
            {
                if (directory.Any(r => r.Order < 0 || r.Order == int.MaxValue) ||
                    directory.Select(r => r.Order).Distinct().Count() != directory.Count) return false;
                var names = directory.OrderBy(r => r.Order).Select(r => r.Name).ToArray();
                foreach (var record in directory)
                {
                    _ = encoding.GetBytes(record.Name); // Every supplied name must be losslessly representable.
                    if (!record.Name.Any(c => c > 127)) continue;
                    if (record.PrimaryName is null || record.PrimaryName.Any(c => c > 255)) return false;
                    string primary = record.PrimaryName.Split(';')[0];
                    int dot = primary.LastIndexOf('.');
                    string stem = dot > 0 ? primary[..dot] : primary;
                    int tilde = stem.LastIndexOf('~');
                    if (tilde > 0 && stem[(tilde + 1)..].All(char.IsAsciiDigit)) stem = stem[..tilde];
                    byte[] prefix = Encoding.Latin1.GetBytes(stem);
                    if (!prefix.Any(b => b >= 128)) return false;
                    string decoded = encoding.GetString(prefix);
                    static string AliasFold(string value) => new(value.Normalize(NormalizationForm.FormKC)
                        .Select(c => c is >= 'a' and <= 'z' ? (char)(c - 32) : c).ToArray());
                    if (!AliasFold(record.Name).StartsWith(AliasFold(decoded), StringComparison.Ordinal) ||
                        !encoding.GetBytes(decoded).AsSpan().SequenceEqual(prefix)) return false;
                    aliasProven = true;
                }
                // ISO aliases fold ASCII case, so that loss cannot establish the
                // case ordering of the supplementary names. Compare the shared
                // namespace evidence with the same ASCII-only fold.
                static string FoldAscii(string name) => new(name.Select(c => c is >= 'a' and <= 'z' ? (char)(c - 32) : c).ToArray());
                var folded = names.Select(FoldAscii).ToArray();
                var sorted = names.OrderBy(n => n, Mastering.JolietNameComparers.ShiftJisByteOrder).ToArray();
                var foldedSorted = folded.OrderBy(n => n, Mastering.JolietNameComparers.ShiftJisByteOrder).ToArray();
                if ((!names.SequenceEqual(sorted) && !folded.SequenceEqual(foldedSorted)) ||
                    folded.Distinct(StringComparer.Ordinal).Count() != folded.Length) return false;
                distinguishes |= !sorted.SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal));
            }
        }
        catch (ArgumentException) { return false; }
        return aliasProven && distinguishes;
    }

    internal static bool HasUnbrandedAsciiOrderingEvidence(IsoMasteringIdentity identity,
        bool primaryXa, bool minimalSupplementaryRoot, bool completeDirectoryMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name)>> directories)
        => HasUnbrandedOrderingEvidence(identity, primaryXa, minimalSupplementaryRoot, completeDirectoryMapping, directories, true);

    internal static bool HasUnbrandedLegacyOrderingEvidence(IsoMasteringIdentity identity,
        bool primaryXa, bool minimalSupplementaryRoot, bool completeDirectoryMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> directories)
    {
        static bool IsProjectedAsciiAlias(string name, string? primary)
        {
            if (primary is null || name.Any(c => c > 127)) return false;
            string stem = primary.Split(';')[0]; int dot = stem.LastIndexOf('.'); if (dot > 0) stem = stem[..dot];
            int tilde = stem.LastIndexOf('~');
            if (tilde is < 1 or > 6 || stem.Length > 8 || tilde + 1 >= stem.Length || stem[tilde + 1] == '0' || !stem[(tilde + 1)..].All(char.IsAsciiDigit)) return false;
            string projected = new(name.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());
            return projected.StartsWith(stem[..tilde], StringComparison.OrdinalIgnoreCase);
        }
        if (directories.Any(d => d.Any(r => r.Order < 0 || r.Order == int.MaxValue) || d.Select(r => r.Order).Distinct().Count() != d.Count)) return false;
        // Known numeric aliases can move relative to the long spelling after
        // separator elision. They do not establish long-name lexical order.
        var names = directories.Select(d => (IReadOnlyList<(int Order, string Name)>)d
            .Where(r => !IsProjectedAsciiAlias(r.Name, r.PrimaryName)).Select(r => (r.Order, r.Name)).ToArray()).ToArray();
        if (!HasUnbrandedOrderingEvidence(identity, primaryXa, minimalSupplementaryRoot, completeDirectoryMapping, names, false)) return false;
        var legacy = directories.SelectMany(d => d).Where(r => r.Name.Any(c => c > 127)).ToArray();
        if (legacy.Length == 0 || legacy.Any(r => r.PrimaryName is null || r.PrimaryName.Any(c => c > 255))) return false;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        int fits = 0;
        foreach (int page in new[] { 932, 936, 949, 950, 1252, 850, 866, 437 })
        {
            Encoding encoding = Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            bool matches = true;
            foreach (var record in legacy)
            {
                try
                {
                    byte[] primary = Encoding.Latin1.GetBytes(record.PrimaryName!.Split(';')[0]);
                    byte[] source = encoding.GetBytes(record.Name);
                    int dot = Array.LastIndexOf(primary, (byte)'.');
                    int stemLength = dot > 0 ? dot : primary.Length;
                    int tilde = Array.LastIndexOf(primary, (byte)'~', stemLength - 1, stemLength);
                    int prefixLength = stemLength;
                    if (tilde > 0 && tilde + 1 < stemLength && primary.AsSpan(tilde + 1, stemLength - tilde - 1).ToArray().All(b => b is >= (byte)'0' and <= (byte)'9'))
                    {
                        if (stemLength > 8 || primary[tilde + 1] == '0') { matches = false; break; }
                        prefixLength = tilde;
                    }
                    else if (primary.Length != source.Length) { matches = false; break; }
                    if (source.Length < prefixLength || !primary.AsSpan(0, prefixLength).ToArray().Any(b => b >= 128)) { matches = false; break; }
                    // A prefix must end at a complete legacy character, not half
                    // of a multibyte sequence; no replacement characters allowed.
                    string prefix = encoding.GetString(primary, 0, prefixLength);
                    if (!encoding.GetBytes(prefix).AsSpan().SequenceEqual(primary.AsSpan(0, prefixLength))) { matches = false; break; }
                    static byte Fold(byte b) => b is >= (byte)'a' and <= (byte)'z' ? (byte)(b - 32) : b;
                    if (!primary.AsSpan(0, prefixLength).ToArray().Select(Fold).SequenceEqual(source.AsSpan(0, prefixLength).ToArray().Select(Fold))) { matches = false; break; }
                    int sourceDot = Array.LastIndexOf(source, (byte)'.');
                    if ((dot > 0) != (sourceDot > 0) || dot > 0 && !primary.AsSpan(dot + 1).ToArray().Select(Fold).SequenceEqual(source.AsSpan(sourceDot + 1).ToArray().Select(Fold))) { matches = false; break; }
                }
                catch (ArgumentException) { matches = false; break; }
            }
            if (matches && ++fits > 1) return false;
        }
        return fits == 1;
    }

    private static bool HasUnbrandedOrderingEvidence(IsoMasteringIdentity identity,
        bool primaryXa, bool minimalSupplementaryRoot, bool completeDirectoryMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name)>> directories, bool requireAscii)
    {
        if (!string.IsNullOrWhiteSpace(identity.SystemId) || !string.IsNullOrWhiteSpace(identity.ApplicationId) ||
            !string.IsNullOrWhiteSpace(identity.DataPreparerId) || primaryXa || !minimalSupplementaryRoot ||
            !completeDirectoryMapping || directories.Count == 0) return false;
        bool distinguishes = false;
        foreach (var directory in directories)
        {
            if (directory.Any(r => r.Order < 0 || r.Order == int.MaxValue || requireAscii && r.Name.Any(c => c > 127)) ||
                directory.Select(r => r.Order).Distinct().Count() != directory.Count) return false;
            var names = directory.OrderBy(r => r.Order).Select(r => r.Name).ToArray();
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
                !names.SequenceEqual(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))) return false;
            distinguishes |= !names.SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal));
        }
        return distinguishes;
    }

    internal static bool HasCdBridgeAliasOrderingEvidence(IsoMasteringIdentity identity,
        bool primaryXa, bool extendedSupplementaryRoot, bool completeDirectoryMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> directories)
    {
        if (!identity.SystemId.Trim().Equals("CD-RTOS CD-BRIDGE", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(identity.ApplicationId) || !string.IsNullOrWhiteSpace(identity.DataPreparerId) ||
            !primaryXa || !extendedSupplementaryRoot || !completeDirectoryMapping || directories.Count == 0) return false;
        bool aliasInversion = false;
        static bool Alias(string name, string? primary)
        {
            if (primary is null) return false;
            string identifier = primary.Split(';')[0];
            int dot = identifier.LastIndexOf('.');
            string stem = dot > 0 ? identifier[..dot] : identifier;
            int tilde = stem.LastIndexOf('~');
            return tilde is > 0 and <= 6 && stem.Length <= 8 && tilde + 1 < stem.Length &&
                stem[(tilde + 1)..].All(char.IsAsciiDigit) && stem[tilde + 1] != '0' &&
                name.StartsWith(stem[..tilde], StringComparison.OrdinalIgnoreCase);
        }
        foreach (var directory in directories)
        {
            if (directory.Any(r => r.Order < 0 || r.Order == int.MaxValue) ||
                directory.Select(r => r.Order).Distinct().Count() != directory.Count ||
                directory.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != directory.Count) return false;
            var records = directory.OrderBy(r => r.Order).ToArray();
            for (int i = 1; i < records.Length; i++)
            {
                var before = records[i - 1]; var after = records[i];
                if (StringComparer.OrdinalIgnoreCase.Compare(before.Name, after.Name) <= 0) continue;
                if (!Alias(before.Name, before.PrimaryName) && !Alias(after.Name, after.PrimaryName)) return false;
                aliasInversion = true;
            }
        }
        return aliasInversion;
    }

    // An encoding declaration does not establish a formatter's record-order policy.
    // Retain observed primary ordering only for the unbranded XA CD-Bridge family,
    // with a complete namespace mapping and no conflicting visible-name ordering.
    internal static bool HasCdBridgePrimaryOrderingEvidence(IsoMasteringIdentity identity,
        bool primaryXa, bool extendedSupplementaryRoot, bool completeDirectoryMapping,
        IReadOnlyList<IReadOnlyList<(int Order, string Name)>> directories)
    {
        if (!identity.SystemId.Trim().Equals("CD-RTOS CD-BRIDGE", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(identity.ApplicationId) || !string.IsNullOrWhiteSpace(identity.DataPreparerId) ||
            !primaryXa || !extendedSupplementaryRoot || !completeDirectoryMapping || directories.Count == 0) return false;
        bool distinguishesCase = false;
        foreach (var directory in directories)
        {
            if (directory.Any(r => r.Order < 0 || r.Order == int.MaxValue) || directory.Select(r => r.Order).Distinct().Count() != directory.Count)
                return false;
            var names = directory.OrderBy(r => r.Order).Select(r => r.Name).ToArray();
            // Case-fold ties leave the order ambiguous; don't choose a policy for them.
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
                !names.SequenceEqual(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))) return false;
            distinguishesCase |= !names.SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal));
        }
        return distinguishesCase;
    }
}






