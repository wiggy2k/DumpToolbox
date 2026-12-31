using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static string[] ExcludeIndependentlyOwnedEmptyDirectoryCandidates(IEnumerable<string> candidates,
        IReadOnlyList<(string SourceName, string PrimaryName, long PrimaryExtent)> populatedSiblings)
    {
        // A source assignment or collision resemblance alone does not own a
        // folder. Require a literal logged sibling name and a unique extent.
        var owned = populatedSiblings.Where(sibling =>
                sibling.SourceName.Equals(sibling.PrimaryName, StringComparison.OrdinalIgnoreCase))
            .GroupBy(sibling => sibling.SourceName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(sibling => sibling.PrimaryExtent).Distinct().Count() == 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return candidates.Where(name => !owned.Contains(name)).Distinct(StringComparer.Ordinal).ToArray();
    }
    private static void SynthesizePrimaryIsoPathTables(
        DicVolumeInfo volume,
        Dictionary<long, byte[]> metadata,
        List<string> warnings)
    {
        if (volume.PrimaryPathTableRecords.Count == 0)
            return;

        byte[] littleEndian = BuildIsoPathTable(volume.PrimaryPathTableRecords, littleEndian: true);
        byte[] bigEndian = BuildIsoPathTable(volume.PrimaryPathTableRecords, littleEndian: false);

        if (volume.PrimaryPathTableSize > 0 && littleEndian.Length != volume.PrimaryPathTableSize)
        {
            warnings.Add(
                $"DIC volDesc path-table records encode to {littleEndian.Length:N0} bytes, while the primary PVD reports " +
                $"{volume.PrimaryPathTableSize:N0} bytes. The parsed records were still used, but this disc should be verified.");
        }

        bool wroteAny = false;
        KeyValuePair<long, byte[]>? pvdPair = metadata
            .Where(pair => IsPrimaryVolumeDescriptor(pair.Value))
            .OrderBy(pair => pair.Key)
            .Select(pair => (KeyValuePair<long, byte[]>?)pair)
            .FirstOrDefault();

        if (pvdPair is KeyValuePair<long, byte[]> pvd)
        {
            ReadOnlySpan<byte> payload = pvd.Value;
            uint pathTableSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(132, 4));
            uint typeL = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(140, 4));
            uint optionalTypeL = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(144, 4));
            uint typeM = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(148, 4));
            uint optionalTypeM = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(152, 4));

            int declaredSize = checked((int)Math.Min(pathTableSize, int.MaxValue));
            WritePathTableCopies(metadata, littleEndian, declaredSize, typeL, optionalTypeL);
            WritePathTableCopies(metadata, bigEndian, declaredSize, typeM, optionalTypeM);
            wroteAny = typeL != 0 || optionalTypeL != 0 || typeM != 0 || optionalTypeM != 0;
        }

        if (!wroteAny && volume.PrimaryPathTableLba is long loggedLba && loggedLba >= 0)
        {
            int declaredSize = volume.PrimaryPathTableSize > 0
                ? checked((int)Math.Min(volume.PrimaryPathTableSize, int.MaxValue))
                : littleEndian.Length;
            WritePathTableCopies(metadata, littleEndian, declaredSize, checked((uint)loggedLba));
            wroteAny = true;
        }

        if (wroteAny)
        {
            warnings.Add(
                $"Reconstructed the primary ISO9660 path table from {volume.PrimaryPathTableRecords.Count:N0} DIC volDesc record(s) " +
                "instead of leaving missing path-table sectors zero-filled.");
        }
    }

    private static bool IsPrimaryVolumeDescriptor(ReadOnlySpan<byte> payload)
    {
        return payload.Length >= CookedSectorSize &&
               payload[0] == 1 &&
               payload[1] == (byte)'C' &&
               payload[2] == (byte)'D' &&
               payload[3] == (byte)'0' &&
               payload[4] == (byte)'0' &&
               payload[5] == (byte)'1';
    }

    private static byte[] BuildIsoPathTable(
        IReadOnlyList<DicPathTableRecord> records,
        bool littleEndian)
    {
        using var stream = new MemoryStream();
        Span<byte> numeric = stackalloc byte[4];

        foreach (DicPathTableRecord record in records)
        {
            int identifierLength = record.Identifier.Length;
            if (identifierLength <= 0 || identifierLength > byte.MaxValue)
                throw new InvalidDataException("DIC ISO9660 path-table entry has an invalid directory identifier length.");

            stream.WriteByte(checked((byte)identifierLength));
            stream.WriteByte(record.ExtendedAttributeLength);

            if (littleEndian)
                BinaryPrimitives.WriteUInt32LittleEndian(numeric, record.ExtentLba);
            else
                BinaryPrimitives.WriteUInt32BigEndian(numeric, record.ExtentLba);
            stream.Write(numeric);

            Span<byte> parent = numeric[..2];
            if (littleEndian)
                BinaryPrimitives.WriteUInt16LittleEndian(parent, record.ParentDirectoryNumber);
            else
                BinaryPrimitives.WriteUInt16BigEndian(parent, record.ParentDirectoryNumber);
            stream.Write(parent);

            stream.Write(record.Identifier);
            if ((identifierLength & 1) != 0)
                stream.WriteByte(0);
        }

        return stream.ToArray();
    }

    private static void WritePathTableCopies(
        Dictionary<long, byte[]> metadata,
        byte[] table,
        int declaredSize,
        params uint[] locations)
    {
        int bytesToStore = declaredSize > 0 ? Math.Max(declaredSize, table.Length) : table.Length;
        int sectorCount = checked((int)Math.Max(1, DivideRoundUp(bytesToStore, CookedSectorSize)));

        foreach (uint location in locations.Distinct())
        {
            if (location == 0)
                continue;

            for (int sector = 0; sector < sectorCount; sector++)
            {
                var payload = new byte[CookedSectorSize];
                int sourceOffset = sector * CookedSectorSize;
                int remaining = table.Length - sourceOffset;
                if (remaining > 0)
                    Buffer.BlockCopy(table, sourceOffset, payload, 0, Math.Min(CookedSectorSize, remaining));
                long targetLba = (long)location + sector;
                if (!metadata.ContainsKey(targetLba))
                    metadata[targetLba] = payload;
            }
        }
    }

    private static string ReadJolietIdentifierForMastering(ReadOnlySpan<byte> descriptor, int offset, int length)
    {
        if (descriptor.Length < offset + length)
            return string.Empty;
        try
        {
            return Encoding.BigEndianUnicode.GetString(descriptor.Slice(offset, length)).Trim('\0', ' ');
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReadPrimaryIdentifierForMastering(ReadOnlySpan<byte> descriptor, int offset, int length)
    {
        if (descriptor.Length < offset + length)
            return string.Empty;
        return Encoding.ASCII.GetString(descriptor.Slice(offset, length)).Trim('\0', ' ');
    }

    private static bool TrySynthesizeJolietMetadata(
        DicVolumeInfo volume,
        Dictionary<long, byte[]> metadata,
        List<string> warnings,
        out JolietRecordOrdering selectedRecordOrdering,
        out JolietPathTableOrdering selectedPathTableOrdering,
        string filenameSourceDescription = "the best filenames available in volDesc",
        IReadOnlyDictionary<string, PrimaryDirectoryMetadata>? directoryMetadata = null,
        CeQuadratLinkTableContext? ceQuadratLinkTable = null,
        JolietRecordOrdering? recordOrderingOverride = null,
        JolietPathTableOrdering? pathTableOrderingOverride = null,
        IReadOnlyList<string>? sourceDirectoryPaths = null,
        JolietNamingVariation? namingVariation = null,
        IReadOnlyList<NeroNriPayloadRequirement>? neroProjects = null,
        byte[]? primaryDescriptorEvidence = null,
        IReadOnlyDictionary<long, uint>? capturedExactRootLengths = null,
        bool nativeUniformXaLayout = false)
    {
        selectedRecordOrdering = recordOrderingOverride ?? JolietRecordOrdering.PreservePrimaryRecordOrder;
        selectedPathTableOrdering = pathTableOrderingOverride ?? JolietPathTableOrdering.PreservePrimaryDirectoryOrder;

        KeyValuePair<long, byte[]>? svdPair = metadata
            .Where(pair => IsJolietSupplementaryDescriptor(pair.Value))
            .Select(pair => (KeyValuePair<long, byte[]>?)pair)
            .FirstOrDefault();

        if (svdPair is null)
            return false;

        long svdLba = svdPair.Value.Key;
        byte[] svd = (byte[])svdPair.Value.Value.Clone();

        uint typeLPathTableLba = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(140, 4));
        uint optionalTypeLPathTableLba = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(144, 4));
        uint typeMPathTableLba = BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(148, 4));
        uint optionalTypeMPathTableLba = BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(152, 4));
        uint rootLba = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(158, 4));

        uint[] pathTableLocations =
        {
            typeLPathTableLba,
            optionalTypeLPathTableLba,
            typeMPathTableLba,
            optionalTypeMPathTableLba
        };
        if (rootLba == 0 || pathTableLocations.All(location => location == 0))
        {
            warnings.Add("A Joliet supplementary volume descriptor was found, but its path-table/root locations are invalid; Joliet metadata was not synthesized.");
            return false;
        }

        // Central mastering-profile detection. The synthesizer supplies immutable descriptor/geometry
        // evidence and receives policy only.
        long svdVss = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(80, 4));
        byte[]? pvd = metadata
            .Where(pair => IsPrimaryVolumeDescriptor(pair.Value))
            .OrderBy(pair => pair.Key)
            .Select(pair => pair.Value)
            .FirstOrDefault() ?? primaryDescriptorEvidence;
        // Every primary path-table copy owns its full declared allocation.
        // Preserving a captured copy after synthesis cannot repair a Joliet
        // pointer that was incorrectly placed inside that allocation.
        var primaryPathTableRanges = new List<(long Start, long Count)>();
        if (pvd is { Length: >= 156 })
        {
            uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(132));
            if (bytes > 0 && bytes == BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(136)))
                foreach (int field in new[] { 140, 144, 148, 152 })
                {
                    uint start = field < 148 ? BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(field))
                        : BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(field));
                    if (start != 0) primaryPathTableRanges.Add((start, DivideRoundUp(bytes, CookedSectorSize)));
                }
        }
        bool OverlapsPrimaryPathTable(long start, long count)
            => primaryPathTableRanges.Any(table => RangesOverlap(start, count, table.Start, table.Count));
        string applicationIdentifier = ReadJolietIdentifierForMastering(svd, 574, 128);
        if (string.IsNullOrWhiteSpace(applicationIdentifier))
        {
            string primaryApplicationIdentifier = pvd is null
                ? string.Empty
                : ReadPrimaryIdentifierForMastering(pvd, 574, 128);
            if (!string.IsNullOrWhiteSpace(primaryApplicationIdentifier))
            {
                applicationIdentifier = primaryApplicationIdentifier;
                warnings.Add($"JOLIET: The SVD mastering application identifier is blank; using PVD application identifier '{primaryApplicationIdentifier}' for profile selection while preserving the original descriptor fields.");
            }
        }

        // The volDesc log normally carries descriptor order, but some log sets only leave exact descriptor
        // sectors in metadata.
        IReadOnlyList<long> primaryDescriptorVssEvidence = volume.PrimaryDescriptorVolumeSpaceSizes.Count > 0
            ? volume.PrimaryDescriptorVolumeSpaceSizes.Select(value => (long)value).ToArray()
            : metadata
                .Where(pair => IsPrimaryVolumeDescriptor(pair.Value))
                .OrderBy(pair => pair.Key)
                .Select(pair => (long)BinaryPrimitives.ReadUInt32LittleEndian(pair.Value.AsSpan(80, 4)))
                .ToArray();
        IReadOnlyList<long> supplementaryDescriptorVssEvidence = volume.SupplementaryDescriptorVolumeSpaceSizes.Count > 0
            ? volume.SupplementaryDescriptorVolumeSpaceSizes.Select(value => (long)value).ToArray()
            : metadata
                .Where(pair => IsJolietSupplementaryDescriptor(pair.Value))
                .OrderBy(pair => pair.Key)
                .Select(pair => (long)BinaryPrimitives.ReadUInt32LittleEndian(pair.Value.AsSpan(80, 4)))
                .ToArray();

        var masteringEvidence = new MasteringEvidence(
            applicationIdentifier,
            primaryDescriptorVssEvidence,
            supplementaryDescriptorVssEvidence,
            svdVss,
            ceQuadratLinkTable is not null,
            Encoding.ASCII.GetString(svd, 88, 3),
            pvd is null ? string.Empty : ReadPrimaryIdentifierForMastering(pvd, 446, 128));
        IMasteringProfile masteringProfile = MasteringProfileDetector.Detect(masteringEvidence);
        string primaryApplicationId = pvd is null
            ? string.Empty
            : ReadPrimaryIdentifierForMastering(pvd, 574, 128);
        var masteringIdentity = new IsoMasteringIdentity(
            pvd is null ? string.Empty : ReadPrimaryIdentifierForMastering(pvd, 8, 32),
            string.IsNullOrWhiteSpace(primaryApplicationId) ? applicationIdentifier : primaryApplicationId,
            pvd is null ? string.Empty : ReadPrimaryIdentifierForMastering(pvd, 446, 128));
        JolietNamingRuleSet namingRuleSet = JolietNamingRuleService.Load();
        foreach (string warning in namingRuleSet.Warnings)
            warnings.Add($"JOLIET: JolietNamingRules.ini warning: {warning}");
        JolietNamingProfile? namingProfile = JolietNamingRuleService.FindMatch(namingRuleSet, masteringIdentity);
        bool winIsoRewrite = namingProfile is null && pvd is not null && HasWinIsoRewriteFingerprint(masteringIdentity, pvd, svd);

        selectedRecordOrdering = recordOrderingOverride ??
            namingProfile?.RecordOrdering ?? (winIsoRewrite ? JolietRecordOrdering.CaseInsensitiveUcs2Identifier : masteringProfile.JolietRecordOrdering);
        selectedPathTableOrdering = pathTableOrderingOverride ??
            namingProfile?.PathTableOrdering ?? (winIsoRewrite ? JolietPathTableOrdering.CaseInsensitiveUcs2Identifier : masteringProfile.JolietPathTableOrdering);
        bool useNativeXaOrder = nativeUniformXaLayout && namingProfile is null &&
            recordOrderingOverride is null && pathTableOrderingOverride is null && namingVariation is null;
        if (useNativeXaOrder)
        {
            selectedRecordOrdering = JolietRecordOrdering.PreservePrimaryRecordOrder;
            selectedPathTableOrdering = JolietPathTableOrdering.PreservePrimaryDirectoryOrder;
        }
        IComparer<string>? jolietRecordIdentifierComparer =
            JolietOrderingCandidates.GetIdentifierComparer(selectedRecordOrdering);
        IComparer<string>? jolietPathTableIdentifierComparer = selectedPathTableOrdering switch
        {
            JolietPathTableOrdering.CaseSensitiveUcs2Identifier => StringComparer.Ordinal,
            JolietPathTableOrdering.CaseInsensitiveUcs2Identifier => StringComparer.OrdinalIgnoreCase,
            JolietPathTableOrdering.LowercaseFoldedUcs2Identifier => JolietNameComparers.LowercaseFoldedUcs2Identifier,
            JolietPathTableOrdering.ShiftJisByteOrder => JolietNameComparers.ShiftJisByteOrder,
            JolietPathTableOrdering.PreservePrimaryRecordDirectoryOrder => JolietNameComparers.NativeDirectoryRecordOrder,
            JolietPathTableOrdering.LittleEndianUcs2ByteOrder => JolietNameComparers.LittleEndianUcs2ByteOrder,
            _ => null
        };
        byte? supplementaryRootXaFileNumber = masteringProfile.SupplementaryRootXaFileNumber;

        if (masteringProfile.MatchedRules.Count > 0)
            warnings.Add($"JOLIET: Mastering profile '{masteringProfile.Name}' selected from evidence: {string.Join("; ", masteringProfile.MatchedRules)}.");
        if (useNativeXaOrder)
            warnings.Add("JOLIET: Complete logged CD-Bridge records have zero-padded XA suffixes with one shared number, and every ordinary source pathname is validated. Preserve native primary record order and path-table numbering for the supplementary tree; explicit ordering profiles and overrides take precedence.");
        if (namingProfile is not null &&
            (namingProfile.FileVersioning != JolietFileVersioning.Unspecified ||
             namingProfile.RecordOrdering is not null ||
             namingProfile.PathTableOrdering is not null))
        {
            warnings.Add(
                $"JOLIET: External mastering profile '{namingProfile.Name}' selected: " +
                $"file versioning={namingProfile.FileVersioning}, records={selectedRecordOrdering}, path table={selectedPathTableOrdering}.");
        }
        if (recordOrderingOverride is not null || pathTableOrderingOverride is not null)
        {
            warnings.Add(
                $"JOLIET: Candidate override selected records={selectedRecordOrdering}, path table={selectedPathTableOrdering}; " +
                "the candidate remains temporary unless every available original whole-image hash matches.");
        }

        // Build minimal Joliet records without copying primary padding. A 14-byte XA System Use record
        // carries ownership, attributes and signature in bytes 0..7 from the primary record. Prefer the SVD
        // root for the supplementary file number and reserved bytes 8..13. If only one record is available,
        // retain its complete XA data.
        static bool IsSemanticXa(ReadOnlySpan<byte> systemUse)
            => systemUse.Length == 14 &&
               systemUse[6] == (byte)'X' && systemUse[7] == (byte)'A';

        static byte[]? CloneSemanticXa(byte[]? systemUse)
        {
            return GetSemanticXaSystemUse(systemUse);
        }

        byte[]? ReadSvdRootXa()
        {
            if (svd.Length < 190)
                return null;

            int svdRootRecordLength = svd[156];
            if (svdRootRecordLength < 34 || 156 + svdRootRecordLength > svd.Length)
                return null;

            ReadOnlySpan<byte> svdRootRecord = svd.AsSpan(156, svdRootRecordLength);
            int identifierLength = svdRootRecord[32];
            int systemUseOffset = 33 + identifierLength + ((identifierLength & 1) == 0 ? 1 : 0);
            if (systemUseOffset >= svdRootRecord.Length)
                return null;

            ReadOnlySpan<byte> svdSystemUse = svdRootRecord[systemUseOffset..];
            return IsSemanticXa(svdSystemUse) ? svdSystemUse.ToArray() : null;
        }

        static byte[] ComposeSupplementaryRootXa(
            byte[]? primaryXa,
            byte[]? supplementaryXa,
            byte? supplementaryRootXaFileNumber)
        {
            bool hasPrimary = primaryXa is { Length: 14 } && IsSemanticXa(primaryXa);
            bool hasSupplementary = supplementaryXa is { Length: 14 } && IsSemanticXa(supplementaryXa);

            if (hasPrimary && hasSupplementary)
            {
                byte[] combined = new byte[14];
                // IDs, attributes and the XA signature are proven by the corresponding
                // primary directory-body record.
                Buffer.BlockCopy(primaryXa!, 0, combined, 0, 8);
                // File number and reserved tail are namespace/record-specific; when the
                // SVD actually contains an XA System Use record it is direct evidence.
                Buffer.BlockCopy(supplementaryXa!, 8, combined, 8, 6);
                return combined;
            }

            if (hasPrimary)
            {
                byte[] combined = (byte[])primaryXa!.Clone();

                // Adaptec Easy CD Creator's CD-ROM XA + Joliet layout uses a distinct
                // supplementary-root XA file number even though the SVD's embedded root
                // directory record has no System Use bytes. The application identifier
                // selects the family and a starting hypothesis, but neither it nor the
                // build fixes this byte. Direct SVD evidence takes precedence above;
                // otherwise complete target verification must prove the chosen value.
                if (supplementaryRootXaFileNumber is byte supplementaryRootFileNumber && combined[8] == 0xFF)
                {
                    combined[8] = supplementaryRootFileNumber;
                    Array.Clear(combined, 9, 5);
                }

                return combined;
            }

            if (hasSupplementary)
                return (byte[])supplementaryXa!.Clone();
            return Array.Empty<byte>();
        }

        bool preserveZero14Padding = pvd is not null && directoryMetadata is not null &&
            HasEasyCdZeroSystemUsePaddingEvidence(masteringIdentity, pvd[156], svd[156],
                pvd.AsSpan(1024, 8).SequenceEqual("CD-XA001"u8) || svd.AsSpan(1024, 8).SequenceEqual("CD-XA001"u8),
                pvd.AsSpan(190, 14).IndexOfAnyExcept((byte)' ') < 0 && svd.AsSpan(190, 14).IndexOfAnyExcept((byte)0) < 0,
                volume.Files.Select(f => f.SystemUse).ToArray(),
                directoryMetadata.Values.Where(d => (d.Flags & (byte)IsoDirectoryRecordFlags.Directory) != 0).Select(d => (d.SelfSystemUse ?? d.SystemUse,
                    d.ParentLinkSystemUse ?? d.SelfSystemUse ?? d.SystemUse)).ToArray());
        if (preserveZero14Padding)
            warnings.Add("JOLIET: Easy CD Creator's native zero-padding layout retains fourteen zero System Use bytes in generated supplementary records; descriptor root records remain unchanged.");
        JolietDirectoryNode root = BuildJolietDirectoryTree(
            volume.Files, volume.DefaultRecordingTime, directoryMetadata, inheritPrimarySystemUse: false, namingVariation: namingVariation,
            sortPrimaryExtensions: selectedRecordOrdering == JolietRecordOrdering.PrimaryOrderWithSortedExtensions, preserveZero14Padding: preserveZero14Padding);

        byte[]? svdRootXa = ReadSvdRootXa();
        byte[]? primaryRootSelfXa = null;
        byte[]? primaryRootParentXa = null;
        if (directoryMetadata is not null &&
            directoryMetadata.TryGetValue("/", out PrimaryDirectoryMetadata? exactPrimaryRoot))
        {
            primaryRootSelfXa = CloneSemanticXa(exactPrimaryRoot.SelfSystemUse ?? exactPrimaryRoot.SystemUse);
            primaryRootParentXa = CloneSemanticXa(exactPrimaryRoot.ParentLinkSystemUse ?? exactPrimaryRoot.SelfSystemUse ?? exactPrimaryRoot.SystemUse);
        }

        void ApplySupplementaryRootSystemUseFallback(JolietDirectoryNode targetRoot)
        {
            byte[] composedSelfXa = ComposeSupplementaryRootXa(primaryRootSelfXa, svdRootXa, supplementaryRootXaFileNumber);
            if (composedSelfXa.Length == 14)
                targetRoot.SelfSystemUse = composedSelfXa;

            // The SVD only embeds one root record, but on an XA root directory the '.' and
            // '..' records describe the same supplementary root object. Use the same proven
            // supplementary tail while retaining each primary record's own attribute prefix.
            byte[] composedParentXa = ComposeSupplementaryRootXa(primaryRootParentXa, svdRootXa, supplementaryRootXaFileNumber);
            if (composedParentXa.Length == 14)
                targetRoot.ParentLinkSystemUse = composedParentXa;
            if (supplementaryRootXaFileNumber is byte rootLinkFileNumber)
            {
                foreach (JolietDirectoryNode child in targetRoot.Children.Values)
                {
                    if (child.SystemUse is { Length: 14 } xa &&
                        xa[6] == (byte)'X' && xa[7] == (byte)'A' && xa[8] == 0xFF)
                        xa[8] = rootLinkFileNumber;
                }
            }
            if (directoryMetadata is not null && directoryMetadata.TryGetValue("/", out var primaryRoot) &&
                BuildJolietEmbeddedNriRecord(primaryRoot.ParentLinkSystemUse, neroProjects ?? []) is byte[] nriRecord)
                targetRoot.ParentLinkSystemUse = (targetRoot.ParentLinkSystemUse ?? []).Concat(nriRecord).ToArray();
        }

        ApplySupplementaryRootSystemUseFallback(root);

        // Some formatters number the primary and supplementary root objects
        // independently. Only hash-verified candidate searches request this
        // convention; retain the primary attributes and all unrelated XA tails.
        if (namingVariation?.RootXaFileNumberOverride is byte candidateRootNumber && svdRootXa is null)
        {
            foreach (byte[]? xa in new[] { root.SelfSystemUse, root.ParentLinkSystemUse })
                if (xa is { Length: 14 } && xa[6] == (byte)'X' && xa[7] == (byte)'A')
                    xa[8] = candidateRootNumber;
            foreach (JolietDirectoryNode child in root.Children.Values)
                if (child.SystemUse is { Length: 14 } xa && primaryRootSelfXa is { Length: 14 } &&
                    xa[6] == (byte)'X' && xa[7] == (byte)'A' && xa[8] == primaryRootSelfXa[8])
                    xa[8] = candidateRootNumber;
        }

        if (supplementaryRootXaFileNumber is byte supplementaryRootFileNumber &&
            svdRootXa is null &&
            primaryRootSelfXa is { Length: 14 } &&
            primaryRootSelfXa[8] == 0xFF)
        {
            warnings.Add($"JOLIET: Easy CD Creator supplied an initial hypothesis for the unlogged supplementary-root XA number (primary FF -> supplementary {supplementaryRootFileNumber:X2}). The formatter version does not prove this byte; size and every supplied target hash must verify it.");
        }

        // Restore missing empty directories only when both the primary Type-L path table
        // and primary directory metadata establish their identity.
        if (directoryMetadata is not null && volume.PrimaryPathTableRecords.Count > 0)
        {
            var nodeByPrimaryExtent = new Dictionary<long, JolietDirectoryNode>();
            foreach (JolietDirectoryNode node in FlattenJolietDirectories(root, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords))
            {
                if (node.PrimaryExtentLba is long extent)
                    nodeByPrimaryExtent.TryAdd(extent, node);
            }

            var metadataByExtent = directoryMetadata.Values
                .Where(item => item.PrimaryExtentLba is not null && (item.Flags & (byte)IsoDirectoryRecordFlags.Directory) != 0)
                .GroupBy(item => item.PrimaryExtentLba!.Value)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.First());

            static string InferMissingJolietDirectoryName(string primaryName, JolietDirectoryNode parent)
            {
                JolietDirectoryNode[] siblingsWithLetters = parent.Children.Values
                    .Where(child => child.Name.Any(char.IsLetter))
                    .ToArray();
                if (siblingsWithLetters.Length > 0 &&
                    siblingsWithLetters.All(child => child.Name == child.Name.ToLowerInvariant()))
                    return primaryName.ToLowerInvariant();
                return primaryName;
            }

            int addedEmptyDirectories = 0;
            int suppliedEmptyDirectories = 0;
            int residualEmptyNames = 0, numericEmptyNames = 0;
            // Snapshot missing children before adding any speculative empty
            // nodes. Later rows cannot manufacture closure by consuming names.
            var missingChildren = volume.PrimaryPathTableRecords.Skip(1)
                .Where(child => !nodeByPrimaryExtent.ContainsKey(child.ExtentLba))
                .GroupBy(child => child.ParentDirectoryNumber).ToDictionary(group => group.Key, group => group.ToArray());
            var extentOwners = volume.PrimaryPathTableRecords.GroupBy(child => child.ExtentLba)
                .ToDictionary(group => group.Key, group => group.Count());
            var emptyNameMaps = new Dictionary<int, IReadOnlyDictionary<string, string>>();
            for (int index = 1; index < volume.PrimaryPathTableRecords.Count; index++)
            {
                DicPathTableRecord record = volume.PrimaryPathTableRecords[index];
                long extent = record.ExtentLba;
                if (nodeByPrimaryExtent.ContainsKey(extent))
                    continue;

                int parentIndex = record.ParentDirectoryNumber - 1;
                if (parentIndex < 0 || parentIndex >= volume.PrimaryPathTableRecords.Count)
                    continue;
                long parentExtent = volume.PrimaryPathTableRecords[parentIndex].ExtentLba;
                if (!nodeByPrimaryExtent.TryGetValue(parentExtent, out JolietDirectoryNode? parent) ||
                    !metadataByExtent.TryGetValue(extent, out PrimaryDirectoryMetadata? primaryMetadata))
                    continue;

                string primaryName = Encoding.Latin1.GetString(record.Identifier).TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(primaryName))
                    continue;
                string parentPath = GetJolietDirectoryNodePath(parent);
                string[] retainedChildren = (sourceDirectoryPaths ?? Array.Empty<string>())
                    .Where(path => path[..Math.Max(1, path.LastIndexOf('/'))].Equals(parentPath, StringComparison.OrdinalIgnoreCase))
                    .Select(path => path[(path.LastIndexOf('/') + 1)..])
                    .Distinct(StringComparer.Ordinal).ToArray();
                string[] sourceNames = retainedChildren
                    .Where(name => SourceJolietPathMatchesPrimaryEntry("/" + name, "/" + primaryName, leafIsFile: false))
                    .Distinct(StringComparer.Ordinal).ToArray();
                var primarySiblings = volume.PrimaryPathTableRecords
                    .Where(sibling => sibling.ParentDirectoryNumber == record.ParentDirectoryNumber && sibling.ExtentLba != extent)
                    .Select(sibling => (Name: Encoding.Latin1.GetString(sibling.Identifier).TrimEnd('\0'), Extent: (long)sibling.ExtentLba))
                    .ToArray();
                var literalSiblingNames = primarySiblings.GroupBy(sibling => sibling.Name, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Extent, StringComparer.OrdinalIgnoreCase);
                var populatedOwners = parent.Children.Values.Where(child =>
                        (child.Files.Count > 0 || child.Children.Count > 0) && child.PrimaryExtentLba is not null &&
                        literalSiblingNames.TryGetValue(child.Name, out long owner) && owner == child.PrimaryExtentLba)
                    .Select(child => (SourceName: child.Name, PrimaryName: child.Name, PrimaryExtent: child.PrimaryExtentLba!.Value))
                    .ToArray();
                sourceNames = ExcludeIndependentlyOwnedEmptyDirectoryCandidates(sourceNames, populatedOwners);
                string? suppliedName = sourceNames.Length == 1 ? sourceNames[0]
                    : supplementaryRootXaFileNumber is not null
                        ? SelectEmptyDirectorySourceName(primaryName, sourceNames) : null;
                if (suppliedName is null && missingChildren.TryGetValue(record.ParentDirectoryNumber, out var missing) &&
                    missing.All(child => extentOwners[child.ExtentLba] == 1))
                {
                    if (!emptyNameMaps.TryGetValue(record.ParentDirectoryNumber, out var map))
                        emptyNameMaps[record.ParentDirectoryNumber] = map = MapCompleteEmptyDirectoryNames(
                            missing.Select(child => Encoding.Latin1.GetString(child.Identifier).TrimEnd('\0')).ToArray(), retainedChildren);
                    if (map.TryGetValue(primaryName, out var recovered))
                    {
                        suppliedName = recovered;
                        if (missing.Length == 1) residualEmptyNames++; else numericEmptyNames++;
                    }
                }
                if (suppliedName is not null) suppliedEmptyDirectories++;
                string jolietName = suppliedName is not null
                    ? NormalizeJolietName(suppliedName, isDirectory: true, namingVariation)
                    : InferMissingJolietDirectoryName(primaryName, parent);
                if (parent.Children.ContainsKey(jolietName))
                    continue;

                // Empty directories use the same semantic-tail policy as populated
                // directories, including independently selected zero-padding layouts.
                primaryMetadata = primaryMetadata with
                {
                    SystemUse = GetSupplementarySystemUse(primaryMetadata.SystemUse, preserveZero14Padding),
                    SelfSystemUse = GetSupplementarySystemUse(primaryMetadata.SelfSystemUse, preserveZero14Padding),
                    ParentLinkSystemUse = GetSupplementarySystemUse(primaryMetadata.ParentLinkSystemUse, preserveZero14Padding)
                };
                var child = new JolietDirectoryNode(jolietName, parent, primaryMetadata);
                parent.Children.Add(jolietName, child);
                nodeByPrimaryExtent[extent] = child;
                addedEmptyDirectories++;
            }

            if (addedEmptyDirectories > 0)
                warnings.Add($"JOLIET: Restored {addedEmptyDirectories:N0} empty directory node(s) from DIC primary path-table evidence; {suppliedEmptyDirectories:N0} name(s) came from retained source folders. Keep empty folders when extracting source files: their long names cannot be recovered from file payloads alone.");
            if (residualEmptyNames + numericEmptyNames > 0)
                warnings.Add($"JOLIET: Recovered {residualEmptyNames:N0} sole empty-child name(s) and {numericEmptyNames:N0} name(s) from complete numeric empty-directory families; native extent ownership was retained.");
        }

        List<JolietDirectoryNode> directories = FlattenJolietDirectories(root, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords);
        if (directories.Count == 0)
            return false;

        // XA tracks can interleave Form 2 sectors excluded from Volume Space Size. Bound directory placement
        // by the maximum of VSS, logged file ends and recovered metadata addresses so valid extents beyond
        // VSS remain usable.
        long logicalAddressLimit = Math.Max(0, volume.VolumeSpaceSize);
        foreach (DicFileRecord file in volume.Files.Where(file => file.ExtentLba >= 0))
        {
            long fileSectors = Math.Max(1, DivideRoundUp(file.DataLength, CookedSectorSize));
            logicalAddressLimit = Math.Max(logicalAddressLimit, checked(file.ExtentLba + fileSectors));
        }
        if (metadata.Count > 0)
            logicalAddressLimit = Math.Max(logicalAddressLimit, checked(metadata.Keys.Max() + 1));

        uint originalSvdRootDataLength = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(166, 4));
        bool preserveExactDirectoryByteLengths = originalSvdRootDataLength > 0 && (originalSvdRootDataLength % CookedSectorSize) != 0;

        // Require the supplementary root to follow the primary allocation, have an unrounded length and map
        // the generated tree one-to-one to primary path-table extents. Adjacency alone cannot establish
        // paired ordering.
        bool hasCompletePrimaryExtentMapping =
            volume.PrimaryPathTableRecords.Count == directories.Count &&
            directories.All(directory => directory.PrimaryExtentLba is not null && directory.PrimaryDataLength is not null) &&
            directories.Select(directory => directory.PrimaryExtentLba!.Value).Distinct().Count() == directories.Count &&
            volume.PrimaryPathTableRecords.Select(record => (long)record.ExtentLba).ToHashSet()
                .SetEquals(directories.Select(directory => directory.PrimaryExtentLba!.Value));
        bool hasPairedPrimaryOrderingEvidence =
            preserveExactDirectoryByteLengths &&
            root.PrimaryExtentLba is long pairedPrimaryRootLba &&
            root.PrimaryDataLength is long pairedPrimaryRootLength &&
            checked(pairedPrimaryRootLba + DivideRoundUp(pairedPrimaryRootLength, CookedSectorSize)) == rootLba &&
            hasCompletePrimaryExtentMapping;

        bool extendedCdBridgeRoot = svd[156] == 48 &&
            (svd.AsSpan(190, 14).ToArray().All(value => value == 0) || svd[196] == (byte)'X' && svd[197] == (byte)'A');
        bool cdBridgePrimaryRoot = primaryRootSelfXa is { Length: 14 } || pvd is not null && pvd[156] == 48 &&
            pvd.AsSpan(190, 14).ToArray().All(value => value == (byte)' ');
        bool hasCdBridgePrimaryOrderingEvidence = namingProfile is null &&
            HasCdBridgePrimaryOrderingEvidence(masteringIdentity, cdBridgePrimaryRoot,
                extendedCdBridgeRoot,
                hasCompletePrimaryExtentMapping, directories.Select(d => (IReadOnlyList<(int Order, string Name)>)
                    d.Children.Values.Select(c => (c.PrimaryRecordOrder, c.Name))
                    .Concat(d.Files.Select(f => (f.PrimaryRecordOrder, f.Name))).ToArray()).ToArray());

        bool hasCdBridgeAliasOrderingEvidence = namingProfile is null &&
            HasCdBridgeAliasOrderingEvidence(masteringIdentity, cdBridgePrimaryRoot,
                extendedCdBridgeRoot,
                hasCompletePrimaryExtentMapping, directories.Select(d => (IReadOnlyList<(int Order, string Name, string? PrimaryName)>)
                    d.Children.Values.Select(c => (c.PrimaryRecordOrder, c.Name, (string?)GetIsoFilename(c.PrimaryPath ?? c.Name)))
                    .Concat(d.Files.Select(f => (f.PrimaryRecordOrder, f.Name, f.PrimaryName))).ToArray()).ToArray());

        bool hasUnbrandedAsciiOrderingEvidence = namingProfile is null &&
            HasUnbrandedAsciiOrderingEvidence(masteringIdentity, primaryRootSelfXa is { Length: 14 }, svd[156] == 34,
                hasCompletePrimaryExtentMapping, directories.Select(d => (IReadOnlyList<(int Order, string Name)>)
                    d.Children.Values.Select(c => (c.PrimaryRecordOrder, c.Name))
                    .Concat(d.Files.Select(f => (f.PrimaryRecordOrder, f.Name))).ToArray()).ToArray());

        bool hasUnbrandedStableAliasOrderingEvidence = namingProfile is null &&
            HasUnbrandedStableAliasOrderingEvidence(masteringIdentity, primaryRootSelfXa is { Length: 14 }, svd[156] == 34,
                hasCompletePrimaryExtentMapping, directories.Select(d => (IReadOnlyList<(int Order, string Name, string? PrimaryName)>)
                    d.Children.Values.Select(c => (c.PrimaryRecordOrder, c.Name, (string?)GetIsoFilename(c.PrimaryPath ?? c.Name)))
                    .Concat(d.Files.Select(f => (f.PrimaryRecordOrder, f.Name, f.PrimaryName))).ToArray()).ToArray(),
                allowUnattributedSystemId: true, allowUnattributedDataPreparer: true);

        bool hasCdBridgeStableAliasOrderingEvidence = namingProfile is null &&
            HasCdBridgeStableAliasOrderingEvidence(masteringIdentity, cdBridgePrimaryRoot, extendedCdBridgeRoot,
                hasCompletePrimaryExtentMapping, directories.Select(d => (IReadOnlyList<(int Order, string Name, string? PrimaryName)>)
                    d.Children.Values.Select(c => (c.PrimaryRecordOrder, c.Name, (string?)GetIsoFilename(c.PrimaryPath ?? c.Name)))
                    .Concat(d.Files.Select(f => (f.PrimaryRecordOrder, f.Name, f.PrimaryName))).ToArray()).ToArray());
        bool hasUnbrandedLegacyOrderingEvidence = namingProfile is null &&
            HasUnbrandedLegacyOrderingEvidence(masteringIdentity, primaryRootSelfXa is { Length: 14 }, svd[156] == 34,
                hasCompletePrimaryExtentMapping, directories.Select(d => (IReadOnlyList<(int Order, string Name, string? PrimaryName)>)
                    d.Children.Values.Select(c => (c.PrimaryRecordOrder, c.Name, (string?)GetIsoFilename(c.PrimaryPath ?? c.Name)))
                    .Concat(d.Files.Select(f => (f.PrimaryRecordOrder, f.Name, f.PrimaryName))).ToArray()).ToArray());

        if ((hasPairedPrimaryOrderingEvidence || hasCdBridgePrimaryOrderingEvidence || hasCdBridgeAliasOrderingEvidence || hasUnbrandedAsciiOrderingEvidence || hasUnbrandedLegacyOrderingEvidence) &&
            recordOrderingOverride is null &&
            pathTableOrderingOverride is null &&
            selectedRecordOrdering == JolietRecordOrdering.CaseSensitiveUcs2Identifier &&
            selectedPathTableOrdering == JolietPathTableOrdering.CaseSensitiveUcs2Identifier)
        {
            selectedRecordOrdering = hasCdBridgeAliasOrderingEvidence
                ? JolietRecordOrdering.PrimaryOrderWithSortedExtensions : JolietRecordOrdering.PreservePrimaryRecordOrder;
            if (hasCdBridgeAliasOrderingEvidence) ReorderPrimaryExtensions(root);
            selectedPathTableOrdering = JolietPathTableOrdering.PreservePrimaryDirectoryOrder;
            jolietRecordIdentifierComparer = null;
            jolietPathTableIdentifierComparer = null;
            if (hasUnbrandedLegacyOrderingEvidence)
            {
                selectedRecordOrdering = JolietRecordOrdering.CaseInsensitiveUcs2Identifier;
                selectedPathTableOrdering = JolietPathTableOrdering.CaseInsensitiveUcs2Identifier;
                jolietRecordIdentifierComparer = StringComparer.OrdinalIgnoreCase;
                jolietPathTableIdentifierComparer = StringComparer.OrdinalIgnoreCase;
            }
            directories = FlattenJolietDirectories(root, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords);
            if (hasUnbrandedLegacyOrderingEvidence)
                warnings.Add("JOLIET: Selected case-insensitive supplementary identifiers for the unbranded legacy-name layout: minimal non-XA supplementary root, complete namespace mapping, ordering agreement outside proven numeric aliases, and exactly one supported legacy encoding reproducing all non-ASCII aliases without split characters or replacements. No writer version or permutation was assumed.");
            else if (hasUnbrandedAsciiOrderingEvidence)
                warnings.Add("JOLIET: Retained logged primary order for the unbranded ASCII layout: minimal supplementary root, no primary XA System Use, complete namespace mapping, and every supplied name consistent with the recorded case-insensitive order. No writer version is inferred and no permutation search was used.");
            else if (hasCdBridgeAliasOrderingEvidence)
                warnings.Add("JOLIET: Selected primary order with sorted extensions for the unbranded XA CD-Bridge layout: complete namespace mapping, an extended zero-padded supplementary root, and ordering inversions explained by matching logged numeric 8.3 aliases. No permutation search was used.");
            else if (hasCdBridgePrimaryOrderingEvidence)
                warnings.Add("JOLIET: Preserved DIC primary record order for the unbranded CD-Bridge layout: an XA primary root, an extended zero-padded supplementary root, a complete directory mapping, and supplied names consistent with the recorded case-insensitive order. No ordering search was used.");
            else warnings.Add(
                "JOLIET: Preserved primary ISO9660 path-table and directory-record order because DIC proves the paired primary/supplementary mastering layout: " +
                "the non-sector-rounded SVD root starts immediately after the primary root allocation and every generated directory maps one-to-one to a primary path-table extent.");
        }

        if (namingProfile is null && recordOrderingOverride is null && pathTableOrderingOverride is null &&
            HasShiftJisOrderingEvidence(hasCompletePrimaryExtentMapping,
                directories.Select(d => (IReadOnlyList<(int Order, string Name, string? PrimaryName)>)
                    d.Children.Values.Select(c => (c.PrimaryRecordOrder, c.Name, (string?)GetIsoFilename(c.PrimaryPath ?? c.Name)))
                    .Concat(d.Files.Select(f => (f.PrimaryRecordOrder, f.Name, f.PrimaryName))).ToArray()).ToArray()))
        {
            selectedRecordOrdering = JolietRecordOrdering.ShiftJisByteOrder;
            selectedPathTableOrdering = JolietPathTableOrdering.ShiftJisByteOrder;
            jolietRecordIdentifierComparer = JolietNameComparers.ShiftJisByteOrder;
            jolietPathTableIdentifierComparer = JolietNameComparers.ShiftJisByteOrder;
            directories = FlattenJolietDirectories(root, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords);
            warnings.Add("JOLIET: Selected Shift-JIS byte order: logged primary aliases prove the encoding, every supplied name is representable, and complete primary ordering agrees with Shift-JIS while distinguishing Unicode order.");
        }

        if ((hasUnbrandedStableAliasOrderingEvidence || hasCdBridgeStableAliasOrderingEvidence) && recordOrderingOverride is null && pathTableOrderingOverride is null &&
            selectedRecordOrdering == JolietRecordOrdering.CaseSensitiveUcs2Identifier &&
            selectedPathTableOrdering == JolietPathTableOrdering.CaseSensitiveUcs2Identifier)
        {
            selectedRecordOrdering = hasCdBridgeStableAliasOrderingEvidence ? JolietRecordOrdering.PreservePrimaryRecordOrder : JolietRecordOrdering.CaseInsensitiveUcs2Identifier;
            selectedPathTableOrdering = hasCdBridgeStableAliasOrderingEvidence ? JolietPathTableOrdering.PreservePrimaryDirectoryOrder : JolietPathTableOrdering.CaseInsensitiveUcs2Identifier;
            jolietRecordIdentifierComparer = hasCdBridgeStableAliasOrderingEvidence ? null : StringComparer.OrdinalIgnoreCase;
            jolietPathTableIdentifierComparer = hasCdBridgeStableAliasOrderingEvidence ? null : StringComparer.OrdinalIgnoreCase;
            directories = FlattenJolietDirectories(root, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords);
            warnings.Add(hasCdBridgeStableAliasOrderingEvidence
                ? "JOLIET: Preserved CD-Bridge primary positions, including opaque tilde aliases: unchanged ASCII aliases prove case-insensitive ordering, while renamed aliases do not prove that their long spellings were independently sorted."
                : "JOLIET: Selected case-insensitive identifiers from complete logged order of unchanged ASCII aliases. Renamed aliases do not establish lexical order, and non-ASCII characters must be case-neutral; their existing Unicode ordering is retained.");
        }
        if (namingProfile is null && recordOrderingOverride is null &&
            selectedRecordOrdering is JolietRecordOrdering.CaseSensitiveUcs2Identifier or JolietRecordOrdering.CaseInsensitiveUcs2Identifier &&
            HasCompatibilityFilenameOrderingEvidence(masteringIdentity, primaryRootSelfXa is { Length: 14 },
                svd[156] == 34, hasCompletePrimaryExtentMapping,
                directories.Select(d => (IReadOnlyList<(int Order, string Name, string? PrimaryName)>)
                    d.Children.Values.Select(c => (c.PrimaryRecordOrder, c.Name, (string?)GetIsoFilename(c.PrimaryPath ?? c.Name)))
                    .Concat(d.Files.Select(f => (f.PrimaryRecordOrder, f.Name, f.PrimaryName))).ToArray()).ToArray()))
        {
            selectedRecordOrdering = JolietRecordOrdering.CompatibilityFilenameCaseInsensitiveIdentifier;
            jolietRecordIdentifierComparer = JolietNameComparers.CompatibilityFilenameCaseInsensitive;
            warnings.Add("JOLIET: Selected filename-stem ordering from complete mapping and unchanged logged aliases that distinguish stem-before-extension comparison. Non-ASCII aliases must also prove compatibility folding through round-trip Shift-JIS. Original spellings are retained; target hashes must verify the result.");
        }
        // A formatter may sort directory records and path-table siblings differently.
        // Infer the latter from the logged path table itself, never from record order.
        if (namingProfile is null && pathTableOrderingOverride is null &&
            selectedPathTableOrdering == JolietPathTableOrdering.CaseSensitiveUcs2Identifier &&
            hasCompletePrimaryExtentMapping)
        {
            var mappedByExtent = directories.ToDictionary(d => d.PrimaryExtentLba!.Value);
            var tableSiblings = volume.PrimaryPathTableRecords.Select((record, index) => (record, index))
                .Where(p => p.index != 0).GroupBy(p => p.record.ParentDirectoryNumber)
                .Select(group => (IReadOnlyList<(int Order, string Name, string? PrimaryName)>)group.Select(p =>
                {
                    var directory = mappedByExtent[p.record.ExtentLba];
                    return (p.index, directory.Name, (string?)GetIsoFilename(directory.PrimaryPath ?? directory.Name));
                }).ToArray()).ToArray();
            if (HasUnbrandedStableAliasOrderingEvidence(masteringIdentity, primaryRootSelfXa is { Length: 14 },
                svd[156] == 34, true, tableSiblings, allowUnattributedSystemId: true, allowUnattributedDataPreparer: true))
            {
                selectedPathTableOrdering = JolietPathTableOrdering.CaseInsensitiveUcs2Identifier;
                jolietPathTableIdentifierComparer = StringComparer.OrdinalIgnoreCase;
                directories = FlattenJolietDirectories(root, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords);
                warnings.Add("JOLIET: Selected case-insensitive path-table sibling order from complete logged path-table aliases, independently of directory-record ordering.");
            }
        }
        if (namingProfile is null && recordOrderingOverride is null && pathTableOrderingOverride is null &&
            hasCompletePrimaryExtentMapping && HasAplixCdWriterOrdinalOrderingEvidence(masteringIdentity) &&
            selectedRecordOrdering is JolietRecordOrdering.CaseSensitiveUcs2Identifier or JolietRecordOrdering.CaseInsensitiveUcs2Identifier &&
            selectedPathTableOrdering is JolietPathTableOrdering.CaseSensitiveUcs2Identifier or JolietPathTableOrdering.CaseInsensitiveUcs2Identifier)
        {
            // Native uppercased primary aliases do not supersede this formatter's
            // evidenced ordering of the original case-preserved Joliet names.
            selectedRecordOrdering=JolietRecordOrdering.CaseSensitiveUcs2Identifier;
            selectedPathTableOrdering=JolietPathTableOrdering.CaseSensitiveUcs2Identifier;
            jolietRecordIdentifierComparer=StringComparer.Ordinal;
            jolietPathTableIdentifierComparer=StringComparer.Ordinal;
            directories=FlattenJolietDirectories(root,jolietPathTableIdentifierComparer,volume.PrimaryPathTableRecords);
            warnings.Add("JOLIET: Logged APLIX CDWRITER 3.00 release 3.20 selects ordinal UCS-2 record and path-table order; primary alias case folding does not change source-name sorting.");
        }
        bool preferredAppendFileVersionSuffix = namingVariation?.AppendFileVersionSuffix ?? namingProfile?.FileVersioning switch
        {
            JolietFileVersioning.None => false,
            JolietFileVersioning.MatchPrimary => InferPrimaryFileVersionPolicy(volume.Files
                .Where(file => (file.Flags & IsoDirectoryRecordFlags.Directory) == 0)
                .Select(file => file.RawFileIdentifier)) ?? true,
            _ => true
        };
        if (namingVariation is null && namingProfile?.FileVersioning == JolietFileVersioning.MatchPrimary)
            warnings.Add($"JOLIET: Naming profile follows the complete logged primary file-version policy; supplementary file suffixes {(preferredAppendFileVersionSuffix ? "use ;1 (or retain the default when evidence is incomplete)" : "are omitted")}.");
        if (winIsoRewrite && namingVariation is null) preferredAppendFileVersionSuffix = false;
        bool appendFileVersionSuffix = preferredAppendFileVersionSuffix;
        if (winIsoRewrite) warnings.Add("JOLIET: WinISO rewrite fingerprint selects case-insensitive unversioned identifiers and a UCS-2 zero root identifier: named preparer, duplicated primary Type-L pointer, and supplementary Type-L-only geometry.");
        if (UsesSelfTimeForSupplementaryParent(masteringIdentity))
        {
            foreach (var directory in directories)
            {
                directory.ParentLinkRecordingTime=directory.SelfRecordingTime;
                directory.ParentLinkRawRecordingTime=directory.SelfRawRecordingTime;
            }
            warnings.Add("JOLIET: The logged RecordNow/PrimoDVD build uses each directory's own timestamp for its supplementary parent link; primary timestamps remain unchanged.");
        }
        foreach (JolietDirectoryNode directory in directories)
            directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);

        // An exact logged byte count can distinguish suffix policies even when
        // both fit the same sector allocation. Explicit caller variants win.
        if (namingVariation is null && preserveExactDirectoryByteLengths &&
            capturedExactRootLengths?.TryGetValue(svdLba, out uint capturedRootLength) == true &&
            capturedRootLength == originalSvdRootDataLength)
        {
            long versioned = ComputeJolietDirectoryDataLength(root, true, jolietRecordIdentifierComparer, roundToSector: false);
            long unversioned = ComputeJolietDirectoryDataLength(root, false, jolietRecordIdentifierComparer, roundToSector: false);
            if (SelectVersioningFromExactRootLength(capturedRootLength, versioned, unversioned, captured: true) is bool selected &&
                selected != appendFileVersionSuffix)
            {
                appendFileVersionSuffix = preferredAppendFileVersionSuffix = selected;
                foreach (var directory in directories)
                    directory.DataLength = ComputeJolietDirectoryDataLength(directory, selected, jolietRecordIdentifierComparer, roundToSector: false);
                warnings.Add($"JOLIET: The captured exact root length ({capturedRootLength:N0} bytes) uniquely selects {(selected ? ";1 versions" : "unversioned file identifiers")}; current record and path-table ordering are retained.");
            }
        }

        static bool RangesOverlap(long aStart, long aCount, long bStart, long bCount)
            => aCount > 0 && bCount > 0 && aStart < checked(bStart + bCount) && bStart < checked(aStart + aCount);

        static string GetJolietDirectoryNodePath(JolietDirectoryNode directory)
        {
            if (directory.Parent is null)
                return "/";

            var parts = new Stack<string>();
            for (JolietDirectoryNode? current = directory; current is not null && current.Parent is not null; current = current.Parent)
                parts.Push(current.Name);

            return "/" + string.Join("/", parts);
        }

        bool TryAllocateLoggedSupplementaryPathTableLayout()
        {
            // When DIC volDesc preserves the supplementary/Joliet path-table records, those records are stronger
            // placement evidence than any inferred contiguous/translated/paired allocator. They give the original
            // extent for every directory plus the directory-number/parent relationship. Use them only when the
            // complete generated Joliet tree maps one-to-one by path and all resulting ranges are safe.
            if (volume.SupplementaryDirectoryHints.Count == 0)
                return false;

            var hintsByPath = volume.SupplementaryDirectoryHints
                .GroupBy(hint => NormalizeIsoPath(hint.Path), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

            if (!hintsByPath.TryGetValue("/", out DicSupplementaryDirectoryHint[]? rootHints) ||
                rootHints.Length != 1 || rootHints[0].ExtentLba != rootLba)
                return false;

            var proposed = new List<(JolietDirectoryNode Directory, long Start, long Count)>();
            foreach (JolietDirectoryNode directory in directories)
            {
                string path = NormalizeIsoPath(GetJolietDirectoryNodePath(directory));
                if (!hintsByPath.TryGetValue(path, out DicSupplementaryDirectoryHint[]? hints) || hints.Length != 1)
                    return false;

                long start = hints[0].ExtentLba;
                long count = DivideRoundUp(directory.DataLength, CookedSectorSize);
                if (start < 0 || count <= 0 || checked(start + count) > logicalAddressLimit)
                    return false;

                foreach (uint tableLba in pathTableLocations.Where(location => location != 0))
                {
                    if (RangesOverlap(start, count, tableLba, 1))
                        return false;
                }

                foreach (DicFileRecord file in volume.Files.Where(file => file.DataLength > 0 && file.ExtentLba >= 0))
                {
                    long fileCount = DivideRoundUp(file.DataLength, CookedSectorSize);
                    if (RangesOverlap(start, count, file.ExtentLba, fileCount))
                        return false;
                }

                if (proposed.Any(existing => RangesOverlap(start, count, existing.Start, existing.Count)))
                    return false;

                proposed.Add((directory, start, count));
            }

            if (proposed.Count != volume.SupplementaryDirectoryHints.Count)
                return false;

            foreach ((JolietDirectoryNode directory, long start, _) in proposed)
                directory.ExtentLba = start;

            string extents = string.Join(", ", volume.SupplementaryDirectoryHints
                .OrderBy(hint => hint.DirectoryNumber)
                .Select(hint => $"{hint.Path}={hint.ExtentLba}"));
            warnings.Add(
                $"Joliet directory placement uses {volume.SupplementaryDirectoryHints.Count:N0} original supplementary path-table record(s) parsed from DIC volDesc; " +
                $"child-directory LBAs are therefore DIC evidence rather than a contiguous allocator guess. Layout: {extents}.");
            return true;
        }

        bool TryAllocateFormatterPackedLayout()
        {
            // Nero can reorder the two namespaces independently. A safe constant
            // translation is not evidence for its child-directory placement.
            // Prefer packed depth-first Joliet order only when the complete tree
            // exactly fills the descriptor-bounded directory allocation.
            bool nero = masteringIdentity.ApplicationId.Contains("NERO", StringComparison.OrdinalIgnoreCase);
            bool toast = masteringIdentity.ApplicationId.Contains("TOAST ISO", StringComparison.OrdinalIgnoreCase) ||
                masteringIdentity.DataPreparerId.Contains("TOAST ISO", StringComparison.OrdinalIgnoreCase);
            bool easyCd = masteringIdentity.ApplicationId.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase);
            bool primoDvd = UsesPrimoDvdVersionedPackedDirectories(masteringIdentity);
            if (primoDvd && !appendFileVersionSuffix) return false;
            bool anonymousXa = namingProfile is null && pvd is not null &&
                HasAnonymousXaPackedFingerprint(masteringIdentity, primaryRootSelfXa is { Length: 14 },
                    svd[156], pvd.AsSpan(1024, 8).SequenceEqual("CD-XA001"u8));
            bool unbrandedPackedWindow = namingProfile is null && svd[156] == 34 && primaryRootSelfXa is not { Length: 14 } &&
                string.IsNullOrWhiteSpace(masteringIdentity.SystemId) && string.IsNullOrWhiteSpace(masteringIdentity.ApplicationId) &&
                string.IsNullOrWhiteSpace(masteringIdentity.DataPreparerId);
            if ((!nero && !toast && !easyCd && !primoDvd && !anonymousXa && !hasUnbrandedLegacyOrderingEvidence && !unbrandedPackedWindow) ||
                !hasCompletePrimaryExtentMapping || directories.Select(d => d.PrimaryExtentLba).Distinct().Count() != directories.Count)
                return false;
            if (primoDvd && directories.Any(d => d.PrimaryExtentLba is not long primaryStart ||
                d.PrimaryDataLength is not > 0 || primaryStart < 0 ||
                primaryStart + DivideRoundUp(d.PrimaryDataLength.Value, CookedSectorSize) > rootLba))
                return false;
            // For an otherwise unidentified writer retain a valid preferred
            // translation. Try exact packed geometry before abandoning versioned
            // identifiers only when that translation cannot hold the full tree.
            if (!nero && !toast && !primoDvd && !anonymousXa && !hasUnbrandedLegacyOrderingEvidence && TryAllocateTranslatedPrimaryLayout())
                // A safe supplementary-before-primary translation has already
                // allocated the complete tree. Do not overwrite it with the
                // later child-after-primary pairing heuristic.
                return root.PrimaryExtentLba > rootLba;
            long limit = logicalAddressLimit;
            foreach (uint table in pathTableLocations.Where(location => location > rootLba)) limit = Math.Min(limit, table);
            foreach (DicFileRecord file in volume.Files.Where(file => file.DataLength > 0 && file.ExtentLba >= rootLba))
                limit = Math.Min(limit, file.ExtentLba);
            long needed = directories.Sum(directory => DivideRoundUp(directory.DataLength, CookedSectorSize));
            if (needed <= 0 || rootLba + needed != limit) return false;
            long cursor = rootLba;
            var ranks = directories.Select((directory, rank) => (directory, rank)).ToDictionary(item => item.directory, item => item.rank);
            IEnumerable<JolietDirectoryNode> Visit(JolietDirectoryNode directory)
            {
                yield return directory;
                foreach (JolietDirectoryNode child in toast && jolietRecordIdentifierComparer is not null
                    ? directory.Children.Values.OrderBy(child => child.Name, jolietRecordIdentifierComparer).ThenBy(child => child.PrimaryRecordOrder)
                    : directory.Children.Values.OrderBy(child => ranks[child]))
                foreach (JolietDirectoryNode descendant in Visit(child)) yield return descendant;
            }
            foreach (JolietDirectoryNode directory in nero || toast || anonymousXa ? Visit(root) : directories)
            {
                directory.ExtentLba = cursor;
                cursor = checked(cursor + DivideRoundUp(directory.DataLength, CookedSectorSize));
            }
            warnings.Add(toast
                ? "Joliet directories use the Toast formatter fingerprint and an exact descriptor-bounded allocation window: packed depth-first record order, independently of path-table numbering."
                : primoDvd
                ? "Joliet directories use the logged PrimoDVD build and an exactly filled descriptor-bounded allocation window: packed primary path-table order retains the profile's versioned identifiers when translated primary allocations would require shortening them."
                : easyCd
                ? "Joliet directories use the Easy CD Creator formatter fingerprint and an exact descriptor-bounded allocation window: packed primary path-table order retains versioned identifiers when longer supplementary records need more sectors than their primary counterparts."
                : anonymousXa
                ? "Joliet directories use packed depth-first identifier order: an anonymous XA formatter, complete primary mapping and exact descriptor-bounded allocation window support this layout independently of primary directory order."
                : nero
                ? "Joliet directory placement uses the Nero formatter fingerprint and a complete tree that exactly fills the SVD-root-to-path-table/file boundary. Directories are packed depth-first in Joliet identifier order, independently of breadth-first path-table numbering; primary extents are not translated. No ordering search was used."
                : "Joliet directory placement uses a complete supplementary tree that exactly fills the SVD-root-to-path-table/file boundary. Packed path-table order is considered before changing file-version policy; encoding evidence or an unbranded minimal-root layout bounds this inference.");
            return true;
        }

        bool TryAllocateTranslatedPrimaryLayout()
        {
            // Root adjacency alone does not prove that every child was translated.
            // Hash-verified depth-first candidates also try a fresh contiguous tree.
            if (namingVariation?.AllocateDirectoriesDepthFirst == true) return false;
            // Some mastering tools build the supplementary/Joliet directory tree as a
            // fixed-LBA translation of the primary ISO9660 directory tree.  The SVD root
            // extent independently establishes the translation delta; we then accept the
            // same delta for children only when every primary directory is mapped and every
            // synthesized range is structurally safe.
            if (root.PrimaryExtentLba is not long primaryRootLba)
                return false;

            long translation = checked((long)rootLba - primaryRootLba);
            // The supplementary tree can precede the primary tree. The SVD
            // establishes the signed offset; the same complete-tree overlap
            // and occupancy checks apply in either direction.
            if (translation == 0)
                return false;

            // A translated child must not land on another primary directory.
            // The primary root can have been written after its children; the
            // root delta alone then produces plausible but unsafe locations.
            var primaryRanges = directories.Where(d => d.PrimaryExtentLba is not null && d.PrimaryDataLength > 0)
                .Select(d => (Start: d.PrimaryExtentLba!.Value, Count: DivideRoundUp(d.PrimaryDataLength!.Value, CookedSectorSize))).ToArray();
            if (primaryRanges.Length != directories.Count) return false;

            var proposed = new List<(JolietDirectoryNode Directory, long Start, long Count)>();
            foreach (JolietDirectoryNode directory in directories)
            {
                if (directory.PrimaryExtentLba is not long primaryLba)
                    return false;

                long start = checked(primaryLba + translation);
                long count = DivideRoundUp(directory.DataLength, CookedSectorSize);
                if (start < 0 || count <= 0 || checked(start + count) > logicalAddressLimit)
                    return false;

                if (primaryRanges.Any(p => RangesOverlap(start, count, p.Start, p.Count)) ||
                    metadata.Any(p => p.Value.Length == CookedSectorSize && p.Value.AsSpan(1, 5).SequenceEqual("CD001"u8) && RangesOverlap(start, count, p.Key, 1)))
                    return false;

                foreach (uint tableLba in pathTableLocations.Where(location => location != 0))
                {
                    if (RangesOverlap(start, count, tableLba, 1))
                        return false;
                }

                foreach (DicFileRecord file in volume.Files.Where(file => file.DataLength > 0 && file.ExtentLba >= 0))
                {
                    long fileCount = DivideRoundUp(file.DataLength, CookedSectorSize);
                    if (RangesOverlap(start, count, file.ExtentLba, fileCount))
                        return false;
                }

                if (proposed.Any(existing => RangesOverlap(start, count, existing.Start, existing.Count)))
                    return false;

                proposed.Add((directory, start, count));
            }

            // The root is the independent SVD anchor for the translation.
            if (proposed.FirstOrDefault(item => ReferenceEquals(item.Directory, root)).Start != rootLba)
                return false;

            foreach ((JolietDirectoryNode directory, long start, _) in proposed)
                directory.ExtentLba = start;

            warnings.Add(
                $"Joliet directory placement follows an SVD-proven fixed-offset primary/supplementary layout: " +
                $"the Joliet root is {translation:+#;-#;0} sector(s) from the primary root, and applying the same translation to every mapped primary directory produces non-overlapping supplementary ranges that avoid files and declared path tables.");
            return true;
        }

        string? pairedPathTableFailure = null;
        bool pairedPathTableLayoutSelected = false;
        bool TryAllocatePairedPrimaryPathTableOrderLayout()
        {
            // Log the first reason the paired allocator rejects a layout.
            bool Reject(string reason)
            {
                pairedPathTableFailure ??= reason;
                return false;
            }

            if (volume.PrimaryPathTableRecords.Count == 0)
                return Reject("primary Type-L path table has no recovered records");
            if (volume.PrimaryPathTableRecords.Count != directories.Count)
            {
                int distinctPrimaryPathExtents = volume.PrimaryPathTableRecords
                    .Select(record => record.ExtentLba)
                    .Distinct()
                    .Count();
                string duplicatePrimaryPathExtents = string.Join(", ", volume.PrimaryPathTableRecords
                    .Select((record, index) => (record, index))
                    .GroupBy(item => item.record.ExtentLba)
                    .Where(group => group.Count() > 1)
                    .Take(12)
                    .Select(group => $"LBA {group.Key:N0}: path-table entries " + string.Join(",", group.Select(item => (item.index + 1).ToString()))));
                JolietDirectoryNode[] mappedDirectories = directories
                    .Where(directory => directory.PrimaryExtentLba is not null)
                    .ToArray();
                int distinctMappedExtents = mappedDirectories
                    .Select(directory => directory.PrimaryExtentLba!.Value)
                    .Distinct()
                    .Count();
                string duplicateMapped = string.Join(", ", mappedDirectories
                    .GroupBy(directory => directory.PrimaryExtentLba!.Value)
                    .Where(group => group.Count() > 1)
                    .Take(12)
                    .Select(group => $"LBA {group.Key:N0}: " + string.Join(" | ", group.Select(GetJolietDirectoryNodePath))));
                string unmapped = string.Join(", ", directories
                    .Where(directory => directory.PrimaryExtentLba is null)
                    .Take(24)
                    .Select(GetJolietDirectoryNodePath));

                return Reject(
                    $"primary path-table directory count {volume.PrimaryPathTableRecords.Count:N0} != generated Joliet directory count {directories.Count:N0}; " +
                    $"primary path-table distinct extents={distinctPrimaryPathExtents:N0}" +
                    (duplicatePrimaryPathExtents.Length > 0 ? $"; duplicate primary path-table extents: {duplicatePrimaryPathExtents}" : string.Empty) + "; " +
                    $"generated directories with mapped primary extents={mappedDirectories.Length:N0}, distinct mapped primary extents={distinctMappedExtents:N0}, " +
                    $"unmapped={directories.Count - mappedDirectories.Length:N0}" +
                    (duplicateMapped.Length > 0 ? $"; duplicate-primary-extent groups: {duplicateMapped}" : string.Empty) +
                    (unmapped.Length > 0 ? $"; first unmapped generated paths: {unmapped}" : string.Empty));
            }
            if (directoryMetadata is null)
                return Reject("primary directory metadata map is unavailable");
            if (root.PrimaryExtentLba is not long primaryRootLba)
                return Reject("generated Joliet root has no mapped primary root extent");
            if (root.PrimaryDataLength is not long primaryRootLength)
                return Reject("generated Joliet root has no mapped primary root byte length");

            long predictedRoot = checked(primaryRootLba + DivideRoundUp(primaryRootLength, CookedSectorSize));
            if (predictedRoot != rootLba)
                return Reject($"SVD root LBA {rootLba:N0} does not equal primary root {primaryRootLba:N0} + its {DivideRoundUp(primaryRootLength, CookedSectorSize):N0}-sector allocation (predicted {predictedRoot:N0})");

            var primaryLengthsByExtent = directoryMetadata.Values
                .Where(item => item.PrimaryExtentLba is not null && item.PrimaryDataLength is not null)
                .GroupBy(item => item.PrimaryExtentLba!.Value)
                .Where(group => group.Select(item => item.PrimaryDataLength!.Value).Distinct().Count() == 1)
                .ToDictionary(group => group.Key, group => group.First().PrimaryDataLength!.Value);

            var proposed = new List<(JolietDirectoryNode Directory, long Start, long Count)>();
            for (int index = 0; index < directories.Count; index++)
            {
                JolietDirectoryNode directory = directories[index];
                DicPathTableRecord primaryRecord = volume.PrimaryPathTableRecords[index];
                long primaryLba = primaryRecord.ExtentLba;

                if (!primaryLengthsByExtent.TryGetValue(primaryLba, out long primaryLength) || primaryLength <= 0)
                    return Reject($"primary path-table entry #{index + 1:N0} at LBA {primaryLba:N0} has no unambiguous parsed primary directory length");

                long start = checked(primaryLba + DivideRoundUp(primaryLength, CookedSectorSize));
                long count = DivideRoundUp(directory.DataLength, CookedSectorSize);
                if (start < 0 || count <= 0)
                    return Reject($"entry #{index + 1:N0} produced invalid supplementary range start={start:N0}, count={count:N0}");
                if (checked(start + count) > logicalAddressLimit)
                    return Reject($"entry #{index + 1:N0} supplementary range LBA {start:N0}-{start + count - 1:N0} exceeds evidence-derived logical ceiling {logicalAddressLimit - 1:N0}");

                foreach (uint tableLba in pathTableLocations.Where(location => location != 0))
                {
                    if (RangesOverlap(start, count, tableLba, 1))
                        return Reject($"entry #{index + 1:N0} supplementary range LBA {start:N0}-{start + count - 1:N0} overlaps declared path-table LBA {tableLba:N0}");
                }

                foreach (DicFileRecord file in volume.Files.Where(file => file.DataLength > 0 && file.ExtentLba >= 0))
                {
                    long fileCount = DivideRoundUp(file.DataLength, CookedSectorSize);
                    if (RangesOverlap(start, count, file.ExtentLba, fileCount))
                        return Reject($"entry #{index + 1:N0} supplementary range LBA {start:N0}-{start + count - 1:N0} overlaps file '{file.Path}' at LBA {file.ExtentLba:N0}-{file.ExtentLba + fileCount - 1:N0}");
                }

                if (proposed.FirstOrDefault(existing => RangesOverlap(start, count, existing.Start, existing.Count)) is var overlap && overlap.Directory is not null)
                    return Reject($"entry #{index + 1:N0} supplementary range LBA {start:N0}-{start + count - 1:N0} overlaps another proposed Joliet directory at LBA {overlap.Start:N0}-{overlap.Start + overlap.Count - 1:N0}");

                proposed.Add((directory, start, count));
            }

            if (proposed.Count == 0)
                return Reject("no supplementary directory ranges were proposed");
            if (!ReferenceEquals(proposed[0].Directory, root))
                return Reject("generated Joliet directory order does not begin with the root directory");
            if (proposed[0].Start != rootLba)
                return Reject($"first paired range starts at LBA {proposed[0].Start:N0}, not SVD root LBA {rootLba:N0}");

            foreach ((JolietDirectoryNode directory, long start, _) in proposed)
                directory.ExtentLba = start;

            pairedPathTableFailure = null;
            pairedPathTableLayoutSelected = true;
            warnings.Add(
                "Joliet directory placement follows a DIC-proven path-table-paired primary/supplementary layout: " +
                "the SVD root sits immediately after the primary root allocation, and primary Type-L path-table directory order maps every supplementary directory to the sector immediately after its corresponding primary directory. " +
                "This permits byte-safe reconstruction even when Joliet long directory names cannot be joined back to primary 8.3 paths by pathname alone.");
            return true;
        }

        bool TryAllocatePairedPrimaryLayout()
        {
            // Some mastering tools place each Joliet directory immediately after the
            // corresponding primary ISO9660 directory instead of reserving one contiguous
            // supplementary-directory area.  This is only accepted when the SVD independently
            // confirms the rule for the root directory and every proposed child range is safe.
            if (root.PrimaryExtentLba is not long primaryRootLba || root.PrimaryDataLength is not long primaryRootLength)
                return false;

            long predictedRoot = checked(primaryRootLba + DivideRoundUp(primaryRootLength, CookedSectorSize));
            bool separateRoot = rootLba < primaryRootLba && rootLba > svdLba &&
                rootLba + DivideRoundUp(root.DataLength, CookedSectorSize) <= primaryRootLba;
            if (predictedRoot != rootLba && !separateRoot)
                return false;
            bool RejectMixedRoot(string reason)
            {
                if (separateRoot) warnings.Add("JOLIET MIXED ROOT: " + reason);
                return false;
            }

            var proposed = new List<(JolietDirectoryNode Directory, long Start, long Count)>();
            foreach (JolietDirectoryNode directory in directories)
            {
                if (directory.PrimaryExtentLba is not long primaryLba || directory.PrimaryDataLength is not long primaryLength)
                    return RejectMixedRoot($"No primary extent/length for {GetJolietDirectoryNodePath(directory)}.");

                long start = ReferenceEquals(directory, root) && separateRoot ? rootLba :
                    checked(primaryLba + DivideRoundUp(primaryLength, CookedSectorSize));
                long count = DivideRoundUp(directory.DataLength, CookedSectorSize);
                if (start < 0 || count <= 0 || checked(start + count) > logicalAddressLimit)
                    return RejectMixedRoot($"Unsafe range {start}+{count} for {GetJolietDirectoryNodePath(directory)}.");
                if (separateRoot && (metadata.Any(pair => pair.Value.Length == CookedSectorSize &&
                        pair.Value.AsSpan(1, 5).SequenceEqual("CD001"u8) && RangesOverlap(start, count, pair.Key, 1)) ||
                    directories.Any(primary => primary.PrimaryExtentLba is long p && primary.PrimaryDataLength is long length &&
                        RangesOverlap(start, count, p, DivideRoundUp(length, CookedSectorSize)))))
                    return RejectMixedRoot($"Proposed range {start}+{count} overlaps a descriptor or primary directory.");

                // Declared Joliet path-table sectors may not be overwritten by directories.
                foreach (uint tableLba in pathTableLocations.Where(location => location != 0))
                {
                    if (RangesOverlap(start, count, tableLba, 1))
                        return RejectMixedRoot($"Proposed range {start}+{count} overlaps path table {tableLba}.");
                }

                // Never place synthesized directory metadata over an ordinary file extent.
                foreach (DicFileRecord file in volume.Files.Where(file => file.DataLength > 0 && file.ExtentLba >= 0))
                {
                    long fileCount = DivideRoundUp(file.DataLength, CookedSectorSize);
                    if (RangesOverlap(start, count, file.ExtentLba, fileCount))
                        return RejectMixedRoot($"Proposed range {start}+{count} overlaps {file.Path} at {file.ExtentLba}+{fileCount}.");
                }

                if (proposed.Any(existing => RangesOverlap(start, count, existing.Start, existing.Count)))
                    return RejectMixedRoot($"Proposed range {start}+{count} overlaps another Joliet directory.");

                proposed.Add((directory, start, count));
            }

            foreach ((JolietDirectoryNode directory, long start, _) in proposed)
                directory.ExtentLba = start;

            warnings.Add(
                "Joliet directory placement follows a DIC-proven paired primary/supplementary layout: " +
                (separateRoot ? "the independently logged SVD root precedes the primary tree, while each child follows its corresponding primary directory."
                    : "the SVD root extent equals the sector immediately after the primary root allocation, and every child directory fits safely immediately after its corresponding primary ISO9660 directory."));
            return true;
        }

        bool TryAllocateSupplementaryBeforePrimaryLayout()
        {
            // An independently logged SVD can also anchor pairs in the opposite
            // order. Use each directory's actual primary identity, not its lexical
            // path-table rank: the two namespaces can order siblings differently.
            if (root.PrimaryExtentLba is not long primaryRoot ||
                rootLba <= svdLba || rootLba + DivideRoundUp(root.DataLength, CookedSectorSize) > primaryRoot ||
                volume.PrimaryPathTableRecords.Count != directories.Count)
                return false;
            bool separateRoot = rootLba + DivideRoundUp(root.DataLength, CookedSectorSize) != primaryRoot;

            var primaryRanges = directoryMetadata?.Values
                .Where(item => item.PrimaryExtentLba is not null && item.PrimaryDataLength > 0)
                .Select(item => (Start: item.PrimaryExtentLba!.Value,
                    Count: DivideRoundUp(item.PrimaryDataLength!.Value, CookedSectorSize)))
                .Distinct().ToArray();
            if (primaryRanges is null || primaryRanges.Length < directories.Count ||
                directories.Select(d => d.PrimaryExtentLba).Distinct().Count() != directories.Count ||
                !volume.PrimaryPathTableRecords.Select(r => (long?)r.ExtentLba).ToHashSet()
                    .SetEquals(directories.Select(d => d.PrimaryExtentLba)))
                return false;

            var proposed = new List<(JolietDirectoryNode Directory, long Start, long Count)>();
            foreach (var directory in directories)
            {
                if (directory.PrimaryExtentLba is not long primaryLba) return false;
                long count = DivideRoundUp(directory.DataLength, CookedSectorSize);
                long start = ReferenceEquals(directory, root) ? rootLba : primaryLba - count;
                if (start < 0 || count <= 0 || start + count > logicalAddressLimit ||
                    metadata.Any(pair => pair.Value.Length == CookedSectorSize && pair.Value.AsSpan(1, 5).SequenceEqual("CD001"u8) && RangesOverlap(start, count, pair.Key, 1)) ||
                    primaryRanges.Any(p => RangesOverlap(start, count, p.Start, p.Count)) ||
                    pathTableLocations.Where(lba => lba != 0).Any(lba => RangesOverlap(start, count, lba, 1)) ||
                    volume.Files.Where(f => f.DataLength > 0 && f.ExtentLba >= 0)
                        .Any(f => RangesOverlap(start, count, f.ExtentLba, DivideRoundUp(f.DataLength, CookedSectorSize))) ||
                    proposed.Any(p => RangesOverlap(start, count, p.Start, p.Count)))
                    return false;
                proposed.Add((directory, start, count));
            }
            foreach (var item in proposed) item.Directory.ExtentLba = item.Start;
            warnings.Add(separateRoot
                ? "Joliet directories precede their corresponding primary directories, with an independently logged SVD root before the path tables; all primary identities are mapped and ranges are protected."
                : "Joliet directories precede their corresponding primary directories: the logged SVD proves root adjacency, every primary identity is mapped, and all supplementary ranges avoid primary metadata, path tables and payloads.");
            return true;
        }

        bool TryAllocateCeQuadratPrimaryExtentOrder()
        {
            // CeQuadrat stores supplementary directories in primary extent order starting at the SVD root. The
            // private bridge follows Joliet UCS-2 path-table order. Require complete bridge coverage and safe
            // ranges for every directory.
            if (ceQuadratLinkTable is null ||
                directories.Count != ceQuadratLinkTable.PrimaryDirectoryExtents.Count ||
                root.PrimaryExtentLba is not long primaryRootLba ||
                primaryRootLba < 0)
                return false;

            var byPrimaryExtent = new Dictionary<uint, JolietDirectoryNode>();
            foreach (JolietDirectoryNode directory in directories)
            {
                if (directory.PrimaryExtentLba is not long primaryLba ||
                    primaryLba < 0 || primaryLba > uint.MaxValue ||
                    !byPrimaryExtent.TryAdd(checked((uint)primaryLba), directory))
                    return false;
            }

            // The context came from the actual primary Type-L path table.  Requiring the
            // exact same extent set prevents an inferred/ambiguous directory mapping from
            // selecting this mastering-specific allocator.
            if (!ceQuadratLinkTable.PrimaryDirectoryExtents.ToHashSet().SetEquals(byPrimaryExtent.Keys))
                return false;

            long cursor = rootLba;
            var proposed = new List<(JolietDirectoryNode Directory, long Start, long Count)>();
            foreach (KeyValuePair<uint, JolietDirectoryNode> pair in byPrimaryExtent.OrderBy(pair => pair.Key))
            {
                JolietDirectoryNode directory = pair.Value;
                long count = DivideRoundUp(directory.DataLength, CookedSectorSize);
                if (count <= 0)
                    return false;

                long start;
                if (ceQuadratLinkTable.ExistingJolietByPrimary is not null)
                {
                    if (!ceQuadratLinkTable.ExistingJolietByPrimary.TryGetValue(pair.Key, out uint provenJolietLba))
                        return false;
                    start = provenJolietLba;
                }
                else
                {
                    start = cursor;
                }
                if (start < 0 || checked(start + count) > logicalAddressLimit)
                    return false;

                foreach (uint tableLba in pathTableLocations.Where(location => location != 0))
                {
                    if (RangesOverlap(start, count, tableLba, 1))
                        return false;
                }

                foreach (DicFileRecord file in volume.Files.Where(file => file.DataLength > 0 && file.ExtentLba >= 0))
                {
                    long fileCount = DivideRoundUp(file.DataLength, CookedSectorSize);
                    if (RangesOverlap(start, count, file.ExtentLba, fileCount))
                        return false;
                }

                proposed.Add((directory, start, count));
                cursor = checked(cursor + count);
            }

            // SVD root extent is the independent anchor: the first primary extent must be
            // the primary root and its supplementary body must start exactly at rootLba.
            JolietDirectoryNode first = proposed[0].Directory;
            if (!ReferenceEquals(first, root) || proposed[0].Start != rootLba)
                return false;

            foreach ((JolietDirectoryNode directory, long start, _) in proposed)
                directory.ExtentLba = start;

            warnings.Add(
                "Joliet directory placement follows the CeQuadrat/WinOnCD layout proven by the private directory-link-table context: " +
                "directory bodies are packed contiguously from the SVD root in ascending primary-directory extent order, independently of Joliet path-table numbering.");
            warnings.Add(
                "JOLIET: CeQuadrat/WinOnCD path-table numbering and private bridge order follow supplementary identifier order; directory allocation follows primary extent order.");
            return true;
        }

        bool TryAllocateSourcePayloadMinimumTwo()
        {
            var proposed = new Dictionary<JolietDirectoryNode, (long Start,long Count)>();
            long Visit(JolietDirectoryNode node)
            {
                long first = node.Files.Where(f => f.DataLength > 0).Select(f => f.ExtentLba).DefaultIfEmpty(long.MaxValue).Min();
                foreach (var child in node.Children.Values) first = Math.Min(first, Visit(child));
                long count = Math.Max(2, DivideRoundUp(node.DataLength, CookedSectorSize));
                if (!ReferenceEquals(node, root) && first == long.MaxValue) throw new InvalidDataException("Unanchored empty directory");
                long start = ReferenceEquals(node, root) ? rootLba : first - count;
                proposed[node] = (start,count);return start;
            }
            try { Visit(root); } catch (InvalidDataException) { return false; }
            foreach (var row in proposed)
            {
                long start=row.Value.Start,count=row.Value.Count;
                if(start<16||start+count>logicalAddressLimit)return false;
                if(pathTableLocations.Where(p=>p!=0).Any(p=>RangesOverlap(start,count,p,1)))return false;
                if(volume.Files.Where(f=>f.DataLength>0).Any(f=>RangesOverlap(start,count,f.ExtentLba,DivideRoundUp(f.DataLength,CookedSectorSize))))return false;
                if(proposed.Any(other=>!ReferenceEquals(row.Key,other.Key)&&RangesOverlap(start,count,other.Value.Start,other.Value.Count)))return false;
            }
            foreach(var row in proposed)row.Key.ExtentLba=row.Value.Start;
            warnings.Add("JOLIET: Nonroot directories precede their first source-file or child-directory allocation, reserving at least two physical sectors; the logged SVD root remains independently anchored. Target verification is required.");return true;
        }

        bool TryAllocateProvenLayout()
        {
            if (namingVariation?.DirectoryAllocation == JolietDirectoryAllocation.SourcePayloadMinimumTwo) return PrimaryTableSafe(TryAllocateSourcePayloadMinimumTwo);
            // Physical pairing belongs to directory identity, independently of
            // supplementary path-table numbering. This explicit recovery policy
            // must not fall back to zipping two differently sorted lists.
            if (namingVariation?.DirectoryAllocation == JolietDirectoryAllocation.PairedSourceAncestry)
                return PrimaryTableSafe(TryAllocatePairedPrimaryLayout);
            return PrimaryTableSafe(TryAllocateLoggedSupplementaryPathTableLayout) || PrimaryTableSafe(TryAllocateCeQuadratPrimaryExtentOrder) ||
                PrimaryTableSafe(TryAllocateFormatterPackedLayout) || PrimaryTableSafe(TryAllocateSupplementaryBeforePrimaryLayout) ||
                PrimaryTableSafe(TryAllocatePairedPrimaryPathTableOrderLayout) || PrimaryTableSafe(TryAllocatePairedPrimaryLayout) ||
                PrimaryTableSafe(TryAllocateTranslatedPrimaryLayout);

            bool PrimaryTableSafe(Func<bool> allocate)
            {
                var original = directories.Select(d => (Node: d, Extent: d.ExtentLba)).ToArray();
                bool originalPairedPolicy = pairedPathTableLayoutSelected;
                int warningCount = warnings.Count;
                if (!allocate()) return false;
                if (!directories.Any(d => OverlapsPrimaryPathTable(d.ExtentLba, DivideRoundUp(d.DataLength, CookedSectorSize)))) return true;
                foreach (var item in original) item.Node.ExtentLba = item.Extent;
                pairedPathTableLayoutSelected = originalPairedPolicy;
                warnings.RemoveRange(warningCount, warnings.Count - warningCount);
                warnings.Add("JOLIET: Rejected a directory layout overlapping a declared primary path-table copy; testing the remaining safe allocations.");
                return false;
            }
        }

        bool requestContiguousAllocation = namingVariation?.AllocateDirectoriesDepthFirst == true || namingVariation?.DirectoryAllocation is JolietDirectoryAllocation.ContiguousPathTable or JolietDirectoryAllocation.ContiguousDepthFirst or JolietDirectoryAllocation.ContiguousPrimaryExtentOrder;
        bool allocatedProvenLayout = !requestContiguousAllocation && TryAllocateProvenLayout();

        if (!allocatedProvenLayout)
        {
            // Try the representation opposite the formatter profile's observed
            // preference before discarding any System Use evidence. Geometry remains
            // an independent constraint and can therefore override the profile.
            appendFileVersionSuffix = namingVariation?.AppendFileVersionSuffix ?? !preferredAppendFileVersionSuffix;
            foreach (JolietDirectoryNode directory in directories)
                directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);

            allocatedProvenLayout = !requestContiguousAllocation && TryAllocateProvenLayout();
            if (allocatedProvenLayout)
            {
                warnings.Add(
                    $"The SVD-proven Joliet directory geometry is incompatible with the mastering profile's preferred " +
                    $"{(preferredAppendFileVersionSuffix ? "versioned" : "unversioned")} file identifiers. " +
                    $"Joliet file identifiers were therefore generated {(appendFileVersionSuffix ? "with ';1' suffixes" : "without version suffixes")} while preserving all inherited System Use evidence.");
            }
        }

        if (!allocatedProvenLayout && directoryMetadata is not null)
        {
            // System Use belongs to an individual directory record, not automatically to
            // every namespace describing the same file.  Preserve it ahead of stripping,
            // and prefer standards-style unversioned Joliet identifiers when testing the
            // stripped variant.  A final versioned+stripped retry remains for compatibility
            // with unusual historical mastering layouts.
            JolietDirectoryNode originalRoot = root;
            List<JolietDirectoryNode> originalDirectories = directories;

            JolietDirectoryNode strippedRoot = BuildJolietDirectoryTree(
                volume.Files, volume.DefaultRecordingTime, directoryMetadata, inheritPrimarySystemUse: false, namingVariation: namingVariation, sortPrimaryExtensions: selectedRecordOrdering == JolietRecordOrdering.PrimaryOrderWithSortedExtensions);
            ApplySupplementaryRootSystemUseFallback(strippedRoot);
            List<JolietDirectoryNode> strippedDirectories = FlattenJolietDirectories(strippedRoot, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords);

            appendFileVersionSuffix = namingVariation?.AppendFileVersionSuffix ?? false;
            foreach (JolietDirectoryNode directory in strippedDirectories)
                directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);

            root = strippedRoot;
            directories = strippedDirectories;
            allocatedProvenLayout = !requestContiguousAllocation && TryAllocateProvenLayout();
            if (allocatedProvenLayout)
            {
                warnings.Add(
                    "The SVD-proven Joliet directory geometry could not be satisfied while inheriting primary ISO9660 System Use bytes. " +
                    "Supplementary records were generated without inherited System Use and with unversioned Joliet file identifiers; all proven extents then fit safely without overlap.");
            }
            else
            {
                appendFileVersionSuffix = namingVariation?.AppendFileVersionSuffix ?? true;
                foreach (JolietDirectoryNode directory in strippedDirectories)
                    directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);

                allocatedProvenLayout = !requestContiguousAllocation && TryAllocateProvenLayout();
                if (allocatedProvenLayout)
                {
                    warnings.Add(
                        "The SVD-proven Joliet directory geometry required omitting inherited primary System Use while retaining ISO9660-style ';1' supplementary file-version suffixes.");
                }
                else
                {
                    root = originalRoot;
                    directories = originalDirectories;
                    appendFileVersionSuffix = preferredAppendFileVersionSuffix;
                    foreach (JolietDirectoryNode directory in directories)
                        directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);
                }
            }
        }

        if (!allocatedProvenLayout)
        {
            // Try compact Joliet representations when the full tree cannot fit contiguously from the SVD root.
            // Files may precede the filesystem on an ISO/UDF bridge. Reject roots inside payloads and stop at the
            // next occupied extent.
            if (volume.Files.Any(file => file.DataLength > 0 && file.ExtentLba < rootLba &&
                checked(file.ExtentLba + DivideRoundUp(file.DataLength, CookedSectorSize)) > rootLba))
                return false;
            long directoryLimit = volume.Files.Where(file => file.DataLength > 0 && file.ExtentLba >= rootLba)
                .Select(file => file.ExtentLba).DefaultIfEmpty(logicalAddressLimit).Min();
            if (OverlapsPrimaryPathTable(rootLba, 1)) return false;
            foreach (var table in primaryPathTableRanges.Where(table => table.Start > rootLba))
                directoryLimit = Math.Min(directoryLimit, table.Start);
            foreach (uint pathTableLocation in pathTableLocations.Where(location => location > rootLba))
                directoryLimit = Math.Min(directoryLimit, pathTableLocation);

            long availableSectors = Math.Max(0, directoryLimit - rootLba);

            bool TryAllocateDefaultContiguous(
                JolietDirectoryNode candidateRoot,
                List<JolietDirectoryNode> candidateDirectories,
                out long neededSectors)
            {
                long cursor = rootLba;
                IEnumerable<JolietDirectoryNode> allocationOrder = candidateDirectories;
                if (namingVariation?.AllocateContiguousDirectoriesInRecordOrder == true &&
                    namingVariation.DirectoryAllocation == JolietDirectoryAllocation.ContiguousPathTable)
                {
                    // Placement and path-table numbering are independent. Do not
                    // renumber nodes while walking the placement order.
                    var placement = new List<JolietDirectoryNode>();
                    var pending = new Queue<JolietDirectoryNode>(); pending.Enqueue(candidateRoot);
                    while (pending.TryDequeue(out var node))
                    {
                        placement.Add(node);
                        foreach (var child in jolietRecordIdentifierComparer is not null
                            ? node.Children.Values.OrderBy(child => child.Name, jolietRecordIdentifierComparer).ThenBy(child => child.PrimaryRecordOrder)
                            : node.Children.Values.OrderBy(child => child.PrimaryRecordOrder)) pending.Enqueue(child);
                    }
                    allocationOrder = placement;
                }
                if (namingVariation?.AllocateDirectoriesDepthFirst == true || namingVariation?.DirectoryAllocation == JolietDirectoryAllocation.ContiguousDepthFirst)
                {
                    var ranks = candidateDirectories.Select((node, rank) => (node, rank)).ToDictionary(item => item.node, item => item.rank);
                    IEnumerable<JolietDirectoryNode> Visit(JolietDirectoryNode node)
                    {
                        yield return node;
                        foreach (var child in namingVariation?.AllocateDirectoriesInRecordOrder == true
                            ? jolietRecordIdentifierComparer is not null
                                ? node.Children.Values.OrderBy(child => child.Name, jolietRecordIdentifierComparer).ThenBy(child => child.PrimaryRecordOrder)
                                : node.Children.Values.OrderBy(child => child.PrimaryRecordOrder)
                            : node.Children.Values.OrderBy(child => ranks[child]))
                        foreach (var descendant in Visit(child)) yield return descendant;
                    }
                    allocationOrder = Visit(candidateRoot);
                }
                if (namingVariation?.DirectoryAllocation == JolietDirectoryAllocation.ContiguousPrimaryExtentOrder)
                {
                    if (candidateDirectories.Any(node => node.PrimaryExtentLba is null))
                    {
                        neededSectors = 0;
                        return false;
                    }
                    // Physical placement is independent of Joliet record sorting
                    // and path-table numbering. Extents come from native DIC logs.
                    allocationOrder = candidateDirectories.OrderBy(node => node.PrimaryExtentLba!.Value);
                }
                foreach (JolietDirectoryNode directory in allocationOrder)
                {
                    directory.ExtentLba = cursor;
                    cursor = checked(cursor + DivideRoundUp(directory.DataLength, CookedSectorSize));
                }

                neededSectors = checked(cursor - rootLba);
                return cursor <= directoryLimit &&
                       candidateDirectories.Count > 0 &&
                       ReferenceEquals(candidateDirectories[0], candidateRoot) &&
                       candidateRoot.ExtentLba == rootLba;
            }

            long originalNeeded;
            if (!TryAllocateDefaultContiguous(root, directories, out originalNeeded))
            {
                bool compactAllocated = false;

                // First prefer standards-style unversioned Joliet identifiers while
                // retaining any inherited System Use evidence.
                appendFileVersionSuffix = namingVariation?.AppendFileVersionSuffix ?? false;
                foreach (JolietDirectoryNode directory in directories)
                    directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);

                if (TryAllocateDefaultContiguous(root, directories, out long unversionedNeeded))
                {
                    compactAllocated = true;
                    warnings.Add(
                        $"The SVD-anchored Joliet directory area provides {availableSectors:N0} sector(s) from LBA {rootLba:N0}. " +
                        $"The ISO9660-style versioned supplementary representation needed {originalNeeded:N0} sector(s), but standards-style unversioned Joliet identifiers need {unversionedNeeded:N0} and fit exactly/safely in the original area. " +
                        "Primary ISO9660 metadata remains unchanged.");
                }
                else if (directoryMetadata is not null)
                {
                    // If inherited primary System Use is what pushes the supplementary
                    // directory bodies over the original allocation, rebuild a Joliet-only
                    // tree without that namespace-specific evidence and retry unversioned.
                    JolietDirectoryNode strippedRoot = BuildJolietDirectoryTree(
                        volume.Files, volume.DefaultRecordingTime, directoryMetadata, inheritPrimarySystemUse: false, namingVariation: namingVariation, sortPrimaryExtensions: selectedRecordOrdering == JolietRecordOrdering.PrimaryOrderWithSortedExtensions);
                    ApplySupplementaryRootSystemUseFallback(strippedRoot);
                    List<JolietDirectoryNode> strippedDirectories = FlattenJolietDirectories(strippedRoot, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords);
                    foreach (JolietDirectoryNode directory in strippedDirectories)
                        directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix: namingVariation?.AppendFileVersionSuffix ?? false, identifierComparer: jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);

                    if (TryAllocateDefaultContiguous(strippedRoot, strippedDirectories, out long strippedUnversionedNeeded))
                    {
                        root = strippedRoot;
                        directories = strippedDirectories;
                        appendFileVersionSuffix = namingVariation?.AppendFileVersionSuffix ?? false;
                        compactAllocated = true;
                        warnings.Add(
                            $"The original Joliet directory window provides {availableSectors:N0} sector(s) from LBA {rootLba:N0}. " +
                            $"The inherited/versioned representation needed {originalNeeded:N0}; omitting primary-only System Use and using unversioned Joliet identifiers reduces it to {strippedUnversionedNeeded:N0} sector(s), which fits safely. " +
                            "DIC primary ISO9660 records are still preserved byte-for-byte.");
                    }
                    else
                    {
                        // Some historical mastering tools retained ';1' in Joliet even
                        // when they did not copy primary System Use. Keep that as the last
                        // compact representation before refusing synthesis.
                        appendFileVersionSuffix = namingVariation?.AppendFileVersionSuffix ?? true;
                        foreach (JolietDirectoryNode directory in strippedDirectories)
                            directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);

                        if (TryAllocateDefaultContiguous(strippedRoot, strippedDirectories, out long strippedVersionedNeeded))
                        {
                            root = strippedRoot;
                            directories = strippedDirectories;
                            compactAllocated = true;
                            warnings.Add(
                                $"The original Joliet directory window provides {availableSectors:N0} sector(s) from LBA {rootLba:N0}. " +
                                $"Omitting inherited primary System Use reduces the supplementary tree from {originalNeeded:N0} to {strippedVersionedNeeded:N0} sector(s), allowing the original SVD-anchored layout to be retained.");
                        }
                    }
                }

                if (!compactAllocated)
                {
                    // Restore the historically conservative representation for diagnostics.
                    appendFileVersionSuffix = preferredAppendFileVersionSuffix;
                    root = BuildJolietDirectoryTree(
                        volume.Files, volume.DefaultRecordingTime, directoryMetadata, inheritPrimarySystemUse: false, namingVariation: namingVariation, sortPrimaryExtensions: selectedRecordOrdering == JolietRecordOrdering.PrimaryOrderWithSortedExtensions);
                    ApplySupplementaryRootSystemUseFallback(root);
                    directories = FlattenJolietDirectories(root, jolietPathTableIdentifierComparer, volume.PrimaryPathTableRecords);
                    foreach (JolietDirectoryNode directory in directories)
                        directory.DataLength = ComputeJolietDirectoryDataLength(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, roundToSector: !preserveExactDirectoryByteLengths, reserveSectorTerminator: namingVariation?.ReserveDirectorySectorTerminator ?? false, appendBlankSectorAfterExactFill: namingVariation?.AppendBlankSectorAfterExactFill ?? false);
                    TryAllocateDefaultContiguous(root, directories, out long finalNeeded);

                    if (!string.IsNullOrWhiteSpace(pairedPathTableFailure))
                        warnings.Add($"JOLIET PAIRED DIAGNOSTIC: {pairedPathTableFailure}.");

                    warnings.Add(
                        $"Joliet metadata needs {finalNeeded:N0} contiguous sector(s) from LBA {rootLba:N0}, " +
                        $"but only {availableSectors:N0} sector(s) are available before other disc content. " +
                        "Version-suffix and primary-System-Use compaction were also tested and still did not fit, " +
                        "and no SVD-validated translated or paired primary/supplementary directory layout could be proven. " +
                        "The supplementary filesystem was left unchanged.");
                    return false;
                }
            }
        }

        byte[] typeLPathTable = BuildJolietPathTable(directories, littleEndian: true);
        byte[] typeMPathTable = BuildJolietPathTable(directories, littleEndian: false);
        if (winIsoRewrite) { typeLPathTable[0] = 2; typeMPathTable[0] = 2; }
        if (typeLPathTable.Length != typeMPathTable.Length)
            throw new InvalidOperationException("Joliet Type-L and Type-M path tables unexpectedly differ in byte length.");

        int pathTableSectorCount = checked((int)DivideRoundUp(typeLPathTable.Length, CookedSectorSize));
        var tableCopies = new List<(uint Lba, bool LittleEndian)>();
        if (typeLPathTableLba != 0) tableCopies.Add((typeLPathTableLba, true));
        if (optionalTypeLPathTableLba != 0) tableCopies.Add((optionalTypeLPathTableLba, true));
        if (typeMPathTableLba != 0) tableCopies.Add((typeMPathTableLba, false));
        if (optionalTypeMPathTableLba != 0) tableCopies.Add((optionalTypeMPathTableLba, false));

        foreach ((uint tableLba, bool littleEndian) in tableCopies)
        {
            long tableStart = tableLba;
            long tableCount = pathTableSectorCount;
            bool overlapsDirectories = directories.Any(directory =>
                RangesOverlap(tableStart, tableCount, directory.ExtentLba, DivideRoundUp(directory.DataLength, CookedSectorSize)));
            bool overlapsFiles = volume.Files
                .Where(file => file.DataLength > 0 && file.ExtentLba >= 0)
                .Any(file => RangesOverlap(tableStart, tableCount, file.ExtentLba, DivideRoundUp(file.DataLength, CookedSectorSize)));
            if (overlapsDirectories || overlapsFiles)
            {
                warnings.Add(
                    $"The Joliet {(littleEndian ? "Type-L" : "Type-M")} path table at LBA {tableLba:N0} overlaps known directory/file content; " +
                    "the supplementary filesystem was left unchanged.");
                return false;
            }
        }

        // Reject a corrupt descriptor that points Type-L and Type-M copies at the
        // same physical bytes.  Same-endian duplicate/optional pointers are harmless.
        foreach (IGrouping<uint, (uint Lba, bool LittleEndian)> group in tableCopies.GroupBy(copy => copy.Lba))
        {
            if (group.Select(copy => copy.LittleEndian).Distinct().Count() > 1)
            {
                warnings.Add(
                    $"The Joliet SVD points Type-L and Type-M path tables at the same LBA {group.Key:N0}; " +
                    "the supplementary filesystem was left unchanged rather than guessing which byte order belongs there.");
                return false;
            }
        }

        // Preserve and populate every path-table copy named by the original exact
        // SVD.  Type-L uses little endian; Type-M uses big endian.  DIC volDesc only
        // prints the primary occurrence, but mainInfo often preserves the complete
        // descriptor including the Type-M location (Black Mirror: L=27, M=28).
        WritePathTableCopies(
            metadata,
            typeLPathTable,
            typeLPathTable.Length,
            typeLPathTableLba,
            optionalTypeLPathTableLba);
        WritePathTableCopies(
            metadata,
            typeMPathTable,
            typeMPathTable.Length,
            typeMPathTableLba,
            optionalTypeMPathTableLba);

        // Install every directory sector.  All file extents remain the original
        // DIC/ISO extents; only the supplementary filesystem metadata is generated.
        bool rootParentUsesSelfIdentifier = false;
        if (root.PrimaryExtentLba is long primaryRootExtent &&
            metadata.TryGetValue(primaryRootExtent, out byte[]? primaryRootSector) &&
            primaryRootSector.Length >= 68)
        {
            int firstLength = primaryRootSector[0];
            if (firstLength >= 34 && firstLength + 34 <= primaryRootSector.Length)
            {
                int second = firstLength;
                rootParentUsesSelfIdentifier = primaryRootSector[second] >= 34 &&
                    primaryRootSector[second + 32] == 1 && primaryRootSector[second + 33] == 0;
            }
        }

        // Use identifier 00 for both special root records only for the paired XA layout with an unrounded SVD
        // root length. The duplicated-PVD layout keeps the conventional supplementary parent ID even when
        // both primary IDs are 00.
        byte[][] primaryCopies = metadata.Values.Where(data => data.Length == CookedSectorSize &&
            data[0] == 1 && data.AsSpan(1, 5).SequenceEqual("CD001"u8)).ToArray();
        bool conventionalCopiedDescriptorRoot = (hasUnbrandedAsciiOrderingEvidence || hasUnbrandedLegacyOrderingEvidence) &&
            primaryCopies.Length > 1 && primaryCopies.Skip(1).All(data => data.AsSpan().SequenceEqual(primaryCopies[0]));
        if (conventionalCopiedDescriptorRoot)
            rootParentUsesSelfIdentifier = false;
        if (pairedPathTableLayoutSelected && preserveExactDirectoryByteLengths &&
            !conventionalCopiedDescriptorRoot)
            rootParentUsesSelfIdentifier = true;

        long? loggedNeroRootParentLength = SelectLoggedNeroRootParentLength(masteringIdentity.ApplicationId, root.ParentLinkDataLength, namingVariation?.UseLoggedRootParentLength == true);
        if (loggedNeroRootParentLength is long rootLinkLength && rootLinkLength != root.DataLength &&
            namingVariation?.PreservePrimaryRootParentLength != true)
            warnings.Add($"JOLIET: Root '..' length remains {rootLinkLength:N0} bytes as logged in the primary root; the supplementary root allocation is {root.DataLength:N0} bytes.");
        foreach (JolietDirectoryNode directory in directories)
        {
            // Allocation fallbacks can replace the tree. Apply this convention
            // to the final nodes, including the rebuilt compact representation.
            if (UsesSelfTimeForSupplementaryParent(masteringIdentity))
            {
                directory.ParentLinkRecordingTime = directory.SelfRecordingTime;
                directory.ParentLinkRawRecordingTime = directory.SelfRawRecordingTime;
            }
            byte[] directoryBytes = BuildJolietDirectoryBytes(directory, appendFileVersionSuffix, jolietRecordIdentifierComparer, rootParentUsesSelfIdentifier, namingVariation?.ReserveDirectorySectorTerminator ?? false,
                directory.Parent is null ? namingVariation?.PreservePrimaryRootParentLength == true ? directory.PrimaryDataLength : loggedNeroRootParentLength : null,
                ReadJolietVolumeSequenceNumber(svd), preserveIdentifierPadding: namingVariation?.PreservePrimaryIdentifierPadding == true);
            int sectors = checked((int)DivideRoundUp(directoryBytes.Length, CookedSectorSize));
            for (int sector = 0; sector < sectors; sector++)
            {
                byte[] payload = new byte[CookedSectorSize];
                int sourceOffset = sector * CookedSectorSize;
                int remaining = directoryBytes.Length - sourceOffset;
                if (remaining > 0)
                    Buffer.BlockCopy(directoryBytes, sourceOffset, payload, 0, Math.Min(CookedSectorSize, remaining));
                metadata[directory.ExtentLba + sector] = payload;
            }
        }

        TrySynthesizeCeQuadratJolietDirectoryLinkTable(metadata, directories, ceQuadratLinkTable, warnings);

        // Patch the existing SVD so its path-table size and root record describe the
        // generated supplementary tree.  Keep all other original SVD fields verbatim.
        uint loggedPathTableLength = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(132, 4));
        uint generatedPathTableLength = checked((uint)typeLPathTable.Length);
        // A logged descriptor can include trailing path-table padding in its
        // declared byte length. Do not replace that direct evidence with the
        // minimal encoded size when both occupy the same sector allocation.
        bool retainLoggedPadding = loggedPathTableLength > generatedPathTableLength &&
            loggedPathTableLength == BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(136, 4)) &&
            DivideRoundUp(loggedPathTableLength, CookedSectorSize) == DivideRoundUp(generatedPathTableLength, CookedSectorSize);
        WriteBothEndianUInt32(svd.AsSpan(132, 8), retainLoggedPadding ? loggedPathTableLength : generatedPathTableLength);
        if (retainLoggedPadding)
            warnings.Add($"Preserved the logged Joliet path-table length ({loggedPathTableLength} bytes), including padding after {generatedPathTableLength} encoded bytes in the same sector allocation.");
        // Keep the four original SVD path-table location fields byte-for-byte.  They
        // are structural evidence from mainInfo and must not be normalized away.
        WriteBothEndianUInt32(svd.AsSpan(158, 8), checked((uint)root.ExtentLba));
        WriteBothEndianUInt32(svd.AsSpan(166, 8), checked((uint)root.DataLength));
        metadata[svdLba] = svd;

        warnings.Add(
            $"Synthesized Joliet filesystem metadata: {directories.Count:N0} director{(directories.Count == 1 ? "y" : "ies")}, " +
            $"{volume.Files.Count:N0} file entr{(volume.Files.Count == 1 ? "y" : "ies")}. " +
            $"DIC does not preserve the original Joliet directory sectors, so the generated Joliet tree uses {filenameSourceDescription}; file LBAs and byte sizes remain original.");
        string pathCopyDescription = string.Join(", ", tableCopies
            .OrderBy(copy => copy.Lba)
            .Select(copy => $"{(copy.LittleEndian ? "Type-L" : "Type-M")} LBA {copy.Lba:N0}"));
        warnings.Add($"Preserved Joliet SVD path-table location evidence and generated every declared copy: {pathCopyDescription}.");
        return true;
    }

    private static void TrySynthesizeCeQuadratFormatterInformationBlock(
        DicVolumeInfo volume,
        Dictionary<long, byte[]> metadata,
        List<string> warnings)
    {
        // CeQuadrat identity is not sufficient to infer a private footer. Possible layouts include no footer,
        // a text block at VSS-1, and a text block at VSS-2 followed by a compact binary block. Preserve exact
        // evidence, but do not invent one of those mutually exclusive layouts from the PVD signature.
        if (volume.VolumeSpaceSize <= 0 || volume.VolumeSpaceSize > uint.MaxValue)
            return;

        bool ceQuadratPvd = false;
        foreach (byte[] payload in metadata.Values)
        {
            if (payload.Length < CookedSectorSize ||
                payload[0] != 1 ||
                payload[1] != (byte)'C' || payload[2] != (byte)'D' ||
                payload[3] != (byte)'0' || payload[4] != (byte)'0' ||
                payload[5] != (byte)'1' || payload[6] != 1)
                continue;

            const int dataPreparerOffset = 446;
            const int dataPreparerLength = 128;
            string preparer = Encoding.ASCII
                .GetString(payload, dataPreparerOffset, dataPreparerLength)
                .TrimEnd(' ', '\0');
            if (IsCeQuadratPreparer(preparer))
            {
                ceQuadratPvd = true;
                break;
            }
        }

        if (!ceQuadratPvd)
            return;

        long firstCandidateLba = Math.Max(0, volume.VolumeSpaceSize - 2);
        long finalCandidateLba = volume.VolumeSpaceSize - 1;
        bool preserved = Enumerable.Range(0, checked((int)(finalCandidateLba - firstCandidateLba + 1)))
            .Select(offset => firstCandidateLba + offset)
            .Any(lba => metadata.TryGetValue(lba, out byte[]? payload) && payload.Any(value => value != 0));
        warnings.Add(preserved
            ? "Preserved exact CeQuadrat/WinOnCD end-of-volume private metadata supplied by the logs or donor evidence."
            : "CeQuadrat/WinOnCD mastering was identified. The PVD signature alone does not select a footer layout. After file restoration, a sole layout allowed by the logged allocation can be checked before unrelated recovery; otherwise the existing footer candidates remain available. Size and every supplied target hash must match before any candidate is accepted.");
    }

    private static void TrySynthesizeCeQuadratJolietDirectoryLinkTable(
        Dictionary<long, byte[]> metadata,
        IReadOnlyList<JolietDirectoryNode> directories,
        CeQuadratLinkTableContext? context,
        List<string> warnings)
    {
        // WinOnCD/CeQuadrat writes a private bridge between the Joliet and primary ISO9660 directory trees.
        // The sector is not referenced by ISO9660, so DIC volDesc quite reasonably does not parse it; however
        // its contents are completely derivable once both directory geometries are proven. Format (all DWORDs
        // little-endian): 0x00 "CeQuadrat Joliet directory link table" (37 bytes) 0x25 seven zero bytes 0x2c
        // directory count 0x30 repeated { Joliet directory LBA, primary directory LBA } rest of the reserved
        // sector range = zero when synthesized
        if (context is null || directories.Count != context.PrimaryDirectoryExtents.Count)
            return;

        // Exact logged/supplied bytes always outrank synthesis.
        if (Enumerable.Range(0, context.ReservedSectorCount)
            .Any(index => metadata.ContainsKey(context.LinkTableLba + index)))
            return;

        var jolietByPrimaryExtent = new Dictionary<uint, JolietDirectoryNode>();
        foreach (JolietDirectoryNode directory in directories)
        {
            if (directory.PrimaryExtentLba is not long primaryLba ||
                primaryLba < 0 || primaryLba > uint.MaxValue ||
                directory.ExtentLba < 0 || directory.ExtentLba > uint.MaxValue)
                return;

            uint primary = checked((uint)primaryLba);
            if (!jolietByPrimaryExtent.TryAdd(primary, directory))
                return;
        }

        if (!context.PrimaryDirectoryExtents.ToHashSet().SetEquals(jolietByPrimaryExtent.Keys)) return;
        var pairs = new List<(uint JolietLba, uint PrimaryLba)>(context.PrimaryDirectoryExtents.Count);
        // In both Mode 1 and Mode 2, order pairs by supplementary path-table number regardless of physical
        // placement.
        var bridgeOrder = directories.Select(directory => checked((uint)directory.PrimaryExtentLba!.Value));
        foreach (uint primaryLba in bridgeOrder)
        {
            if (!jolietByPrimaryExtent.TryGetValue(primaryLba, out JolietDirectoryNode? directory))
                return;

            pairs.Add((checked((uint)directory.ExtentLba), primaryLba));
        }

        byte[]? payload = BuildCeQuadratJolietLinkTablePayload(pairs, context.ReservedSectorCount);
        if (payload is null)
            return;

        for (int sectorIndex = 0; sectorIndex < context.ReservedSectorCount; sectorIndex++)
        {
            byte[] sectorPayload = new byte[CookedSectorSize];
            payload.AsSpan(sectorIndex * CookedSectorSize, CookedSectorSize).CopyTo(sectorPayload);
            metadata[context.LinkTableLba + sectorIndex] = sectorPayload;
        }
        warnings.Add(
            $"Synthesized CeQuadrat/WinOnCD Joliet directory link table across {context.ReservedSectorCount:N0} sector(s) from LBA {context.LinkTableLba:N0}: " +
            $"{pairs.Count:N0} proven Joliet↔primary directory extent pair(s), in supplementary path-table order. " +
            "Unused reserved bytes are zero because observed dirty tail bytes are not derivable; sector protection fields are regenerated from the synthesized payload.");
    }

    internal static byte[]? BuildCeQuadratJolietLinkTablePayload(
        IReadOnlyList<(uint JolietLba, uint PrimaryLba)> pairs,
        int reservedSectorCount,
        IReadOnlyList<uint>? primaryOrder = null)
    {
        if (primaryOrder is not null)
        {
            if (pairs.Select(p => p.PrimaryLba).Distinct().Count() != pairs.Count ||
                primaryOrder.Count != pairs.Count || !primaryOrder.ToHashSet().SetEquals(pairs.Select(p => p.PrimaryLba))) return null;
            var byPrimary = pairs.ToDictionary(p => p.PrimaryLba);
            pairs = primaryOrder.Select(p => byPrimary[p]).ToArray();
        }
        if (reservedSectorCount <= 0)
            return null;
        const int pairStart = 48;
        int capacity = checked(reservedSectorCount * CookedSectorSize);
        if (pairStart + checked(pairs.Count * 8) > capacity)
            return null;

        byte[] payload = new byte[capacity];
        ReadOnlySpan<byte> signature = "CeQuadrat Joliet directory link table"u8;
        signature.CopyTo(payload);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(44, 4), checked((uint)pairs.Count));
        int offset = pairStart;
        foreach ((uint jolietLba, uint primaryLba) in pairs)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset, 4), jolietLba);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset + 4, 4), primaryLba);
            offset += 8;
        }
        return payload;
    }

    private static bool IsVolumeDescriptorTerminator(ReadOnlySpan<byte> payload)
    {
        return payload.Length >= CookedSectorSize &&
               payload[0] == 255 &&
               payload[1] == (byte)'C' &&
               payload[2] == (byte)'D' &&
               payload[3] == (byte)'0' &&
               payload[4] == (byte)'0' &&
               payload[5] == (byte)'1' &&
               payload[6] == 1;
    }

    private static string ReadIsoAsciiField(byte[] payload, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset + length > payload.Length)
            return string.Empty;

        return Encoding.ASCII.GetString(payload, offset, length).TrimEnd(' ', '\0');
    }

    private static bool IsJolietSupplementaryDescriptor(byte[] payload)
    {
        return payload.Length >= CookedSectorSize &&
               payload[0] == 2 &&
               payload[1] == (byte)'C' &&
               payload[2] == (byte)'D' &&
               payload[3] == (byte)'0' &&
               payload[4] == (byte)'0' &&
               payload[5] == (byte)'1' &&
               payload[6] == 1 &&
               payload[88] == (byte)'%' &&
               payload[89] == (byte)'/' &&
               payload[90] is (byte)'@' or (byte)'C' or (byte)'E';
    }

    internal static byte[]? BuildJolietEmbeddedNriRecord(byte[]? systemUse, IReadOnlyList<NeroNriPayloadRequirement> requirements)
    {
        if (systemUse is null || systemUse.Length < 34) return null;
        // XA directories put their fourteen-byte attributes before the nested
        // Nero record. The caller composes those attributes separately; translate
        // only the complete embedded record, retaining its own logged attributes.
        if (systemUse.Length >= 48 && systemUse[6] == 'X' && systemUse[7] == 'A')
            systemUse = systemUse.AsSpan(14).ToArray();
        int length = systemUse[0], identifierLength = systemUse[32];
        if (length != systemUse.Length || identifierLength == 0 || 33 + identifierLength > length) return null;
        string name = Encoding.Latin1.GetString(systemUse, 33, identifierLength);
        string unversioned = Regex.Replace(name, @";\d+$", "");
        if (!NeroNriDetector.IsProjectFileName(unversioned)) return null;
        uint lba = BinaryPrimitives.ReadUInt32LittleEndian(systemUse.AsSpan(2));
        uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(systemUse.AsSpan(10));
        if (!requirements.Any(requirement => requirement.FileName.Equals(unversioned, StringComparison.OrdinalIgnoreCase) &&
            requirement.ExtentLba == lba && requirement.DataLength == bytes) ||
            BinaryPrimitives.ReadUInt32BigEndian(systemUse.AsSpan(6)) != lba ||
            BinaryPrimitives.ReadUInt32BigEndian(systemUse.AsSpan(14)) != bytes) return null;
        int originalSystemOffset = 33 + identifierLength + (identifierLength % 2 == 0 ? 1 : 0);
        if (originalSystemOffset > length) return null;
        byte[] identifier = Encoding.BigEndianUnicode.GetBytes(name);
        var result = new byte[DirectoryRecordLength(identifier.Length, length - originalSystemOffset)];
        systemUse.AsSpan(0, 33).CopyTo(result);
        result[0] = checked((byte)result.Length); result[32] = checked((byte)identifier.Length);
        identifier.CopyTo(result, 33);
        systemUse.AsSpan(originalSystemOffset).CopyTo(result.AsSpan(33 + identifier.Length + 1));
        return result;
    }

    internal static byte[]? GetSemanticJolietSystemUse(byte[]? systemUse)
    {
        if (systemUse is null) return null;
        for (int start = 0; start + 14 <= systemUse.Length; start++)
        {
            if (systemUse.AsSpan(0, start).ContainsAnyExcept((byte)0)) break;
            int position = start;
            while (position + 14 <= systemUse.Length)
            {
                bool xa = systemUse[position + 6] == 'X' && systemUse[position + 7] == 'A';
                bool apple = systemUse[position] == 'A' && systemUse[position + 1] == 'A' &&
                    systemUse[position + 2] == 14 && systemUse[position + 3] == 2;
                if (!xa && !apple) break;
                position += 14;
            }
            if (position == systemUse.Length) return systemUse.AsSpan(start).ToArray();
        }
        return null;
    }

    internal static byte[]? GetSemanticXaSystemUse(byte[]? systemUse)
    {
        if (systemUse is null || systemUse.Length < 14) return null;
        int prefixLength = systemUse.Length - 14;
        // Primary short-name records may pad up to a fixed XA field position.
        // That padding is not part of the semantic tail in the Joliet record.
        if (systemUse[prefixLength + 6] != (byte)'X' || systemUse[prefixLength + 7] != (byte)'A' ||
            systemUse.AsSpan(0, prefixLength).ContainsAnyExcept((byte)0)) return null;
        return systemUse.AsSpan(prefixLength, 14).ToArray();
    }

    private static JolietDirectoryNode BuildJolietDirectoryTree(
        IReadOnlyList<DicFileRecord> files,
        DateTimeOffset defaultRecordingTime,
        IReadOnlyDictionary<string, PrimaryDirectoryMetadata>? primaryDirectoryMetadata = null,
        bool inheritPrimarySystemUse = true,
        JolietNamingVariation? namingVariation = null,
        bool sortPrimaryExtensions = false,
        bool preserveZero14Padding = false)
    {
        byte[]? SelectSupplementarySystemUse(byte[]? systemUse)
        {
            // Recognize the 14-byte XA System Use field by the ASCII XA signature at bytes 6..7. Only the
            // selected padding variant may retain fourteen zeros.
            return GetSupplementarySystemUse(systemUse, preserveZero14Padding);
        }

        PrimaryDirectoryMetadata StripNonSemanticSystemUse(PrimaryDirectoryMetadata metadata)
            => metadata with
            {
                SystemUse = SelectSupplementarySystemUse(metadata.SystemUse),
                SelfSystemUse = SelectSupplementarySystemUse(metadata.SelfSystemUse),
                ParentLinkSystemUse = SelectSupplementarySystemUse(metadata.ParentLinkSystemUse)
            };

        PrimaryDirectoryMetadata rootMetadata = primaryDirectoryMetadata is not null &&
            primaryDirectoryMetadata.TryGetValue("/", out PrimaryDirectoryMetadata? loggedRoot)
                ? loggedRoot
                : new PrimaryDirectoryMetadata(defaultRecordingTime, (byte)IsoDirectoryRecordFlags.Directory);
        if (!inheritPrimarySystemUse)
            rootMetadata = StripNonSemanticSystemUse(rootMetadata);
        var root = new JolietDirectoryNode(string.Empty, null, rootMetadata);
        var physicalDirectoryBindings = BindPhysicalPrimaryDirectories(files, primaryDirectoryMetadata, namingVariation);

        foreach (DicFileRecord file in files
                     .OrderBy(file => file.Sequence)
                     .ThenBy(file => file.Path, StringComparer.Ordinal))
        {
            string normalized = NormalizeIsoPath(file.Path, namingVariation?.PreserveSourceNullSuffix == true).Trim('/');
            if (string.IsNullOrWhiteSpace(normalized))
                continue;

            string[] components = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string[] primaryComponents = NormalizeIsoPath(file.OriginalPath ?? file.Path).Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (components.Length == 0)
                continue;

            JolietDirectoryNode directory = root;
            string currentPath = string.Empty;
            for (int i = 0; i < components.Length - 1; i++)
            {
                string name = NormalizeJolietName(components[i], isDirectory: true, namingVariation);
                currentPath = currentPath.Length == 0 ? "/" + name : currentPath + "/" + name;
                if (!directory.Children.TryGetValue(name, out JolietDirectoryNode? child))
                {
                    PrimaryDirectoryMetadata metadata = new(defaultRecordingTime, (byte)IsoDirectoryRecordFlags.Directory);
                    if (primaryDirectoryMetadata is not null)
                    {
                        // Each matched file already proves its primary path. Use that
                        // parent identity before projecting a long directory spelling;
                        // several truncated sibling names can share the same projection.
                        string primaryParent = "/" + string.Join('/', primaryComponents.Take(i + 1));
                        if (physicalDirectoryBindings.TryGetValue(currentPath, out var physicalMetadata))
                            metadata = physicalMetadata;
                        else if (primaryComponents.Length == components.Length &&
                            primaryDirectoryMetadata.TryGetValue(primaryParent, out PrimaryDirectoryMetadata? exactMetadata))
                            metadata = exactMetadata;
                        else if (TryResolvePrimaryDirectoryMetadata(currentPath, primaryDirectoryMetadata, out PrimaryDirectoryMetadata logged))
                            metadata = logged;
                    }
                    if (!inheritPrimarySystemUse)
                        metadata = StripNonSemanticSystemUse(metadata);

                    // Reuse a directory node when the primary extent matches and only the case of its Joliet spelling
                    // differs.
                    if (metadata.PrimaryExtentLba is long mappedExtent)
                    {
                        child = directory.Children.Values.FirstOrDefault(existing =>
                            existing.PrimaryExtentLba is long existingExtent && existingExtent == mappedExtent);
                    }

                    if (child is null)
                    {
                        child = new JolietDirectoryNode(name, directory, metadata);
                        directory.Children.Add(name, child);
                    }
                }
                directory = child;
            }

            string fileName = NormalizeJolietName(components[^1], isDirectory: false, namingVariation);
            if (string.IsNullOrWhiteSpace(fileName))
                continue;

            if (!directory.Files.Any(existing => existing.Name.Equals(fileName, StringComparison.Ordinal) &&
                    ((existing.Flags & (byte)IsoDirectoryRecordFlags.Associated) != 0) == IsAssociated(file)))
                directory.Files.Add(new JolietFileNode(
                    fileName,
                    file.ExtentLba,
                    file.DataLength,
                    file.RecordingTime ?? defaultRecordingTime,
                    (byte)file.Flags,
                    inheritPrimarySystemUse ? file.SystemUse : SelectSupplementarySystemUse(file.SystemUse),
                    file.RawRecordingTime,
                    file.Sequence,
                    file.SupplementaryOnlyZeroLengthAlias, file.IdentifierPadding, primaryComponents.LastOrDefault()));
        }

        if (sortPrimaryExtensions) ReorderPrimaryExtensions(root);
        return root;
    }

    private static void ReorderPrimaryExtensions(JolietDirectoryNode root)
    {
            var pending = new Queue<JolietDirectoryNode>();
            pending.Enqueue(root);
            while (pending.TryDequeue(out var node))
            {
                foreach (var child in node.Children.Values) pending.Enqueue(child);
                var slots = node.Files.OrderBy(file => file.PrimaryRecordOrder).ToArray();
                var order = GetPrimaryExtensionOrder(slots.Select(file => file.SupplementaryOnlyZeroLengthAlias ? null : file.PrimaryName).ToArray());
                node.Files.Clear();
                for (int index = 0; index < slots.Length; index++)
                    node.Files.Add(slots[order[index]] with { PrimaryRecordOrder = slots[index].PrimaryRecordOrder });
            }
    }

    internal static int[] GetPrimaryExtensionOrder(IReadOnlyList<string?> primaryNames)
    {
        var order = Enumerable.Range(0, primaryNames.Count).ToArray();
        static string Identifier(string name) => name.Split(';')[0];
        static string Stem(string name)
        {
            name = Identifier(name);
            int dot = name.LastIndexOf('.');
            return dot > 0 ? name[..dot] : name;
        }
        foreach (var group in order.Where(index => primaryNames[index] is not null)
                     .GroupBy(index => Stem(primaryNames[index]!), StringComparer.OrdinalIgnoreCase))
        {
            var slots = group.ToArray();
            var sorted = slots.OrderBy(index => Identifier(primaryNames[index]!), StringComparer.OrdinalIgnoreCase).ToArray();
            for (int index = 0; index < slots.Length; index++) order[slots[index]] = sorted[index];
        }
        return order;
    }

    private static List<JolietDirectoryNode> FlattenJolietDirectories(
        JolietDirectoryNode root,
        IComparer<string>? jolietIdentifierComparer = null,
        IReadOnlyList<DicPathTableRecord>? primaryOrder = null)
    {
        var ranks = (primaryOrder ?? []).Select((record, index) => (record.ExtentLba, index))
            .GroupBy(p => (long)p.ExtentLba).ToDictionary(g => g.Key, g => g.First().index);
        var result = new List<JolietDirectoryNode>();
        var queue = new Queue<JolietDirectoryNode>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            JolietDirectoryNode current = queue.Dequeue();
            current.DirectoryNumber = result.Count + 1;
            result.Add(current);

            // Joliet requires each hierarchy level to be ordered by its visible,
            // case-sensitive UCS-2 identifier. A mastering profile may retain primary
            // ISO9660 numbering only when independent evidence proves that exception.
            IEnumerable<JolietDirectoryNode> children = jolietIdentifierComparer is JolietNameComparers.NativeDirectoryRecordOrderComparer
                ? current.Children.Values.OrderBy(node => node.PrimaryRecordOrder).ThenBy(node => node.Name, StringComparer.Ordinal)
                : jolietIdentifierComparer is not null
                ? current.Children.Values
                    .OrderBy(node => node.Name, jolietIdentifierComparer)
                    .ThenBy(node => GetIsoFilename(node.PrimaryPath ?? node.Name), StringComparer.Ordinal)
                : current.Children.Values
                    .OrderBy(node => node.PrimaryExtentLba is long lba && ranks.TryGetValue(lba, out int rank) ? rank : int.MaxValue)
                    .ThenBy(node => GetIsoFilename(node.PrimaryPath ?? node.Name), StringComparer.Ordinal)
                    .ThenBy(node => node.Name, StringComparer.Ordinal);

            foreach (JolietDirectoryNode child in children)
                queue.Enqueue(child);
        }

        if (jolietIdentifierComparer is null && primaryOrder is not null)
        {
            // Preserving primary numbering means preserving the complete logged
            // sequence, not merely sorting siblings before a breadth-first walk.
            // Some writers order cousin groups independently of their parents.
            int[]? order = GetCompletePrimaryDirectoryOrder(
                result.Select(node => (node.PrimaryExtentLba, node.Parent?.PrimaryExtentLba)).ToArray(),
                primaryOrder.Select(record => (long)record.ExtentLba).ToArray());
            if (order is not null)
            {
                result = order.Select(index => result[index]).ToList();
                for (int index = 0; index < result.Count; index++)
                    result[index].DirectoryNumber = index + 1;
            }
        }
        return result;
    }

    internal static int[]? GetCompletePrimaryDirectoryOrder(
        IReadOnlyList<(long? Extent, long? ParentExtent)> directories, IReadOnlyList<long> primaryExtents)
    {
        if (directories.Count == 0 || directories.Count != primaryExtents.Count ||
            primaryExtents.Distinct().Count() != primaryExtents.Count ||
            directories.Any(node => node.Extent is null) ||
            directories.Select(node => node.Extent).Distinct().Count() != directories.Count)
            return null;
        var ranks = primaryExtents.Select((extent, index) => (extent, index))
            .ToDictionary(item => item.extent, item => item.index);
        if (directories[0].ParentExtent is not null || directories[0].Extent != primaryExtents[0]) return null;
        foreach (var node in directories)
            if (!ranks.TryGetValue(node.Extent!.Value, out int rank) ||
                node.ParentExtent is long parent && (!ranks.TryGetValue(parent, out int parentRank) || parentRank >= rank))
                return null;
        return Enumerable.Range(0, directories.Count).OrderBy(index => ranks[directories[index].Extent!.Value]).ToArray();
    }

    // formatter-specific Joliet comparers live in Mastering/JolietNameComparers.cs.

    internal static bool JolietRecordNeedsNextSector(int recordLength, int remaining, bool reserveSectorTerminator)
        => recordLength > remaining || reserveSectorTerminator && recordLength == remaining;

    private static long ComputeJolietDirectoryDataLength(
        JolietDirectoryNode directory,
        bool appendFileVersionSuffix = true,
        IComparer<string>? identifierComparer = null,
        bool roundToSector = true, bool reserveSectorTerminator = false, bool appendBlankSectorAfterExactFill = false)
    {
        var recordLengths = new List<int>
        {
            DirectoryRecordLength(1, directory.SelfSystemUse?.Length ?? 0), // .
            DirectoryRecordLength(1, directory.ParentLinkSystemUse?.Length ?? 0)  // ..
        };

        var lengthItems = directory.Children.Values
            .Select(node => (Order: node.PrimaryRecordOrder, Name: node.Name, Length: DirectoryRecordLength(Encoding.BigEndianUnicode.GetByteCount(node.Name), node.SystemUse?.Length ?? 0), SupplementaryOnlyAlias: false, Directory: true))
            .Concat(directory.Files.Select(file => (Order: file.PrimaryRecordOrder, Name: file.Name, Length: DirectoryRecordLength(Encoding.BigEndianUnicode.GetByteCount(appendFileVersionSuffix ? file.Name + ";1" : file.Name), file.SystemUse?.Length ?? 0), SupplementaryOnlyAlias: file.SupplementaryOnlyZeroLengthAlias, Directory: false)))
            .ToList();

        if (identifierComparer is not null)
        {
            lengthItems = JolietOrderingCandidates.OrderRecords(lengthItems, identifierComparer,
                item => item.Directory, item => item.Name, item => item.Order)
                .ToList();
        }
        else
        {
            // Keep primary record order. Insert supplementary-only zero-byte aliases at their
            // case-insensitive Joliet sort positions because they have no primary sequence.
            var ordered = lengthItems
                .Where(item => !item.SupplementaryOnlyAlias)
                .OrderBy(item => item.Order)
                .ThenBy(item => item.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var alias in lengthItems
                         .Where(item => item.SupplementaryOnlyAlias)
                         .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(item => item.Order))
            {
                int insertAt = ordered.FindIndex(item =>
                    StringComparer.OrdinalIgnoreCase.Compare(item.Name, alias.Name) > 0);
                if (insertAt < 0)
                    ordered.Add(alias);
                else
                    ordered.Insert(insertAt, alias);
            }
            lengthItems = ordered;
        }

        recordLengths.AddRange(lengthItems.Select(item => item.Length));

        int position = 0;
        foreach (int recordLength in recordLengths)
        {
            int withinSector = position % CookedSectorSize;
            int remaining = CookedSectorSize - withinSector;
            if (JolietRecordNeedsNextSector(recordLength, remaining, reserveSectorTerminator))
                position += remaining;
            position += recordLength;
        }

        if (!roundToSector)
            return Math.Max(1, position);
        // Some formatters retain an empty sector after a directory whose last
        // record fills a sector exactly. Its record packing stays unchanged.
        if (appendBlankSectorAfterExactFill && position > 0 && position % CookedSectorSize == 0)
            return checked(position + CookedSectorSize);
        return Math.Max(CookedSectorSize, checked((int)(DivideRoundUp(position, CookedSectorSize) * CookedSectorSize)));
    }

    private static byte[] BuildJolietDirectoryBytes(
        JolietDirectoryNode directory,
        bool appendFileVersionSuffix = true,
        IComparer<string>? identifierComparer = null,
        bool rootParentUsesSelfIdentifier = false, bool reserveSectorTerminator = false, long? rootParentLength = null,
        ushort volumeSequenceNumber = 1, bool preserveIdentifierPadding = false)
    {
        byte[] result = new byte[checked((int)directory.DataLength)];
        int position = 0;

        void AppendRecord(uint extentLba, uint dataLength, byte flags, byte[] identifier, DateTimeOffset recordingTime, byte[]? systemUse, byte[]? rawRecordingTime, byte identifierPadding = 0)
        {
            int recordLength = DirectoryRecordLength(identifier.Length, systemUse?.Length ?? 0);
            int withinSector = position % CookedSectorSize;
            int remaining = CookedSectorSize - withinSector;
            if (JolietRecordNeedsNextSector(recordLength, remaining, reserveSectorTerminator))
                position += remaining;

            Span<byte> record = result.AsSpan(position, recordLength);
            WriteDirectoryRecord(record, extentLba, dataLength, flags, identifier, recordingTime, systemUse, rawRecordingTime, volumeSequenceNumber);
            if (preserveIdentifierPadding && identifier.Length % 2 == 0 && 33 + identifier.Length < record.Length)
                record[33 + identifier.Length] = identifierPadding;
            position += recordLength;
        }

        AppendRecord(
            checked((uint)directory.ExtentLba),
            checked((uint)directory.DataLength),
            directory.SelfFlags,
            new byte[] { 0 },
            directory.SelfRecordingTime,
            directory.SelfSystemUse,
            directory.SelfRawRecordingTime);

        JolietDirectoryNode parent = directory.Parent ?? directory;
        AppendRecord(
            checked((uint)parent.ExtentLba),
            checked((uint)(rootParentLength ?? parent.DataLength)),
            directory.ParentLinkFlags,
            directory.Parent is null && rootParentUsesSelfIdentifier ? new byte[] { 0 } : new byte[] { 1 },
            directory.ParentLinkRecordingTime,
            directory.ParentLinkSystemUse,
            directory.ParentLinkRawRecordingTime);

        var records = directory.Children.Values
            .Select(child => new JolietOutputRecord(
                child.PrimaryRecordOrder,
                child.Name,
                checked((uint)child.ExtentLba),
                checked((uint)child.DataLength),
                (byte)(child.Flags | (byte)IsoDirectoryRecordFlags.Directory),
                Encoding.BigEndianUnicode.GetBytes(child.Name),
                child.RecordingTime,
                child.SystemUse,
                child.RawRecordingTime,
                false, child.IdentifierPadding))
            .Concat(directory.Files.Select(file => new JolietOutputRecord(
                file.PrimaryRecordOrder,
                file.Name,
                checked((uint)file.ExtentLba),
                checked((uint)file.DataLength),
                file.Flags,
                Encoding.BigEndianUnicode.GetBytes(appendFileVersionSuffix ? file.Name + ";1" : file.Name),
                file.RecordingTime,
                file.SystemUse,
                file.RawRecordingTime,
                file.SupplementaryOnlyZeroLengthAlias, file.IdentifierPadding)));

        List<JolietOutputRecord> orderedRecords;
        if (identifierComparer is not null)
        {
            orderedRecords = JolietOrderingCandidates.OrderRecords(records, identifierComparer,
                record => (record.Flags & (byte)IsoDirectoryRecordFlags.Directory) != 0, record => record.SortName, record => record.SortOrder)
                .ToList();
        }
        else
        {
            orderedRecords = records
                .Where(record => !record.SupplementaryOnlyZeroLengthAlias)
                .OrderBy(record => record.SortOrder)
                .ThenBy(record => record.SortName, StringComparer.Ordinal)
                .ToList();
            foreach (JolietOutputRecord alias in records
                         .Where(record => record.SupplementaryOnlyZeroLengthAlias)
                         .OrderBy(record => record.SortName, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(record => record.SortOrder))
            {
                int insertAt = orderedRecords.FindIndex(record =>
                    StringComparer.OrdinalIgnoreCase.Compare(record.SortName, alias.SortName) > 0);
                if (insertAt < 0)
                    orderedRecords.Add(alias);
                else
                    orderedRecords.Insert(insertAt, alias);
            }
        }

        foreach (JolietOutputRecord record in orderedRecords)
            AppendRecord(record.ExtentLba, record.DataLength, record.Flags, record.Identifier, record.RecordingTime, record.SystemUse, record.RawRecordingTime, record.IdentifierPadding);

        return result;
    }

    private static byte[] BuildJolietPathTable(
        IReadOnlyList<JolietDirectoryNode> directories,
        bool littleEndian)
    {
        using var stream = new MemoryStream();
        Span<byte> number = stackalloc byte[4];
        Span<byte> parentNumber = stackalloc byte[2];

        foreach (JolietDirectoryNode directory in directories)
        {
            byte[] identifier = directory.Parent is null
                ? new byte[] { 0 }
                : Encoding.BigEndianUnicode.GetBytes(directory.Name);

            if (identifier.Length > byte.MaxValue)
                throw new InvalidOperationException($"Joliet directory name '{directory.Name}' is too long for an ISO path-table record.");

            stream.WriteByte((byte)identifier.Length);
            stream.WriteByte(0);

            if (littleEndian)
                BinaryPrimitives.WriteUInt32LittleEndian(number, checked((uint)directory.ExtentLba));
            else
                BinaryPrimitives.WriteUInt32BigEndian(number, checked((uint)directory.ExtentLba));
            stream.Write(number);

            ushort parent = checked((ushort)(directory.Parent?.DirectoryNumber ?? 1));
            if (littleEndian)
                BinaryPrimitives.WriteUInt16LittleEndian(parentNumber, parent);
            else
                BinaryPrimitives.WriteUInt16BigEndian(parentNumber, parent);
            stream.Write(parentNumber);

            stream.Write(identifier, 0, identifier.Length);
            if ((identifier.Length & 1) != 0)
                stream.WriteByte(0);
        }

        return stream.ToArray();
    }

    internal static ushort ReadJolietVolumeSequenceNumber(ReadOnlySpan<byte> descriptor)
    {
        // Preserve the original SVD root volume number, including zero.
        if (descriptor.Length < 190 || descriptor[0] != 2 ||
            !descriptor.Slice(1, 5).SequenceEqual("CD001"u8) || descriptor[156] < 34 ||
            (descriptor[181] & 2) == 0) return 1;
        ushort little = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.Slice(184, 2));
        ushort big = BinaryPrimitives.ReadUInt16BigEndian(descriptor.Slice(186, 2));
        return little == big ? little : (ushort)1;
    }

    private static void WriteDirectoryRecord(
        Span<byte> record,
        uint extentLba,
        uint dataLength,
        byte flags,
        ReadOnlySpan<byte> identifier,
        DateTimeOffset recordingTime,
        ReadOnlySpan<byte> systemUse,
        ReadOnlySpan<byte> rawRecordingTime,
        ushort volumeSequenceNumber)
    {
        record.Clear();
        record[0] = checked((byte)record.Length);
        record[1] = 0;
        WriteBothEndianUInt32(record.Slice(2, 8), extentLba);
        WriteBothEndianUInt32(record.Slice(10, 8), dataLength);

        // Seven-byte ISO9660 recording date/time.  Month/day zero is invalid;
        // preserve DIC's real per-file timestamp when available and use a valid
        // volume-level fallback for synthetic directory records.
        if (rawRecordingTime.Length == 7)
            rawRecordingTime.CopyTo(record.Slice(18, 7));
        else
            WriteIsoDirectoryTimestamp(record.Slice(18, 7), recordingTime);

        record[25] = flags;
        record[26] = 0;
        record[27] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(28, 2), volumeSequenceNumber);
        BinaryPrimitives.WriteUInt16BigEndian(record.Slice(30, 2), volumeSequenceNumber);
        record[32] = checked((byte)identifier.Length);
        identifier.CopyTo(record.Slice(33, identifier.Length));

        int systemUseOffset = 33 + identifier.Length + ((identifier.Length & 1) == 0 ? 1 : 0);
        if (!systemUse.IsEmpty)
            systemUse.CopyTo(record.Slice(systemUseOffset, systemUse.Length));
    }

    private static void WriteIsoDirectoryTimestamp(Span<byte> destination, DateTimeOffset value)
    {
        if (destination.Length < 7)
            throw new ArgumentException("ISO directory timestamp requires seven bytes.", nameof(destination));

        // ISO9660 stores the year as years since 1900 and the GMT displacement
        // in signed 15-minute intervals.  DIC timestamps are already expressed
        // with an explicit offset, so preserve that local wall-clock time.
        int year = Math.Clamp(value.Year, 1900, 2155);
        int quarterHours = (int)Math.Round(value.Offset.TotalMinutes / 15.0, MidpointRounding.AwayFromZero);
        quarterHours = Math.Clamp(quarterHours, -48, 52);

        destination[0] = checked((byte)(year - 1900));
        destination[1] = checked((byte)Math.Clamp(value.Month, 1, 12));
        destination[2] = checked((byte)Math.Clamp(value.Day, 1, DateTime.DaysInMonth(year, Math.Clamp(value.Month, 1, 12))));
        destination[3] = checked((byte)Math.Clamp(value.Hour, 0, 23));
        destination[4] = checked((byte)Math.Clamp(value.Minute, 0, 59));
        destination[5] = checked((byte)Math.Clamp(value.Second, 0, 59));
        destination[6] = unchecked((byte)(sbyte)quarterHours);
    }

    private static bool TryParseDicTimestamp(string text, out DateTimeOffset value)
    {
        value = default;
        Match match = Regex.Match(
            text.Trim(),
            @"^(?<year>\d{4})-(?<month>\d{2})-(?<day>\d{2})(?:T|\s+)(?<hour>\d{2}):(?<minute>\d{2}):(?<second>\d{2})(?:\.(?<fraction>\d+))?\s*(?<offset>[+-]\d{2}:\d{2})$");
        if (!match.Success)
            return false;

        if (!int.TryParse(match.Groups["year"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int year) ||
            !int.TryParse(match.Groups["month"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int month) ||
            !int.TryParse(match.Groups["day"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
            !int.TryParse(match.Groups["hour"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int hour) ||
            !int.TryParse(match.Groups["minute"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minute) ||
            !int.TryParse(match.Groups["second"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int second) ||
            year < 1900 || year > 2155 || month < 1 || month > 12 || day < 1 ||
            day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59)
        {
            // DIC can emit sentinel values such as 1900-00-00. Treat those as
            // unavailable rather than encoding an invalid ISO directory date.
            return false;
        }

        string offsetText = match.Groups["offset"].Value;
        if (offsetText.Length != 6 ||
            !int.TryParse(offsetText.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int offsetHours) ||
            !int.TryParse(offsetText.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int offsetMinutes) ||
            offsetMinutes > 59)
            return false;

        TimeSpan offset = new(offsetHours, offsetMinutes, 0);
        if (offsetText[0] == '-')
            offset = -offset;
        if (offset < TimeSpan.FromHours(-14) || offset > TimeSpan.FromHours(14))
            return false;

        int milliseconds = 0;
        string fraction = match.Groups["fraction"].Value;
        if (fraction.Length > 0)
        {
            string msText = (fraction + "000")[..3];
            _ = int.TryParse(msText, NumberStyles.None, CultureInfo.InvariantCulture, out milliseconds);
        }

        try
        {
            value = new DateTimeOffset(year, month, day, hour, minute, second, milliseconds, offset);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryReadVolumeDescriptorTimestamp(ReadOnlySpan<byte> descriptor, out DateTimeOffset value)
    {
        value = default;
        // ISO9660 volume creation date/time is a 17-byte ASCII field at offset 813:
        // YYYYMMDDHHMMSScc plus a signed 15-minute GMT displacement byte.
        if (descriptor.Length < 830)
            return false;

        ReadOnlySpan<byte> field = descriptor.Slice(813, 17);
        string digits = Encoding.ASCII.GetString(field.Slice(0, 16));
        if (!digits.All(char.IsDigit) ||
            !int.TryParse(digits.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int year) ||
            !int.TryParse(digits.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int month) ||
            !int.TryParse(digits.AsSpan(6, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
            !int.TryParse(digits.AsSpan(8, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int hour) ||
            !int.TryParse(digits.AsSpan(10, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int minute) ||
            !int.TryParse(digits.AsSpan(12, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int second) ||
            !int.TryParse(digits.AsSpan(14, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int centiseconds) ||
            year < 1900 || year > 2155 || month < 1 || month > 12 || day < 1 ||
            day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59)
            return false;

        sbyte offsetQuarters = unchecked((sbyte)field[16]);
        if (offsetQuarters < -48 || offsetQuarters > 52)
            offsetQuarters = 0;

        try
        {
            value = new DateTimeOffset(
                year, month, day, hour, minute, second,
                Math.Clamp(centiseconds, 0, 99) * 10,
                TimeSpan.FromMinutes(offsetQuarters * 15));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static int DirectoryRecordLength(int identifierLength, int systemUseLength = 0)
    {
        int length = 33 + identifierLength;
        if ((identifierLength & 1) == 0)
            length++;
        length = checked(length + systemUseLength);
        if (length > byte.MaxValue)
            throw new InvalidOperationException("A generated Joliet directory record exceeds the ISO9660 255-byte record limit.");
        return length;
    }

    private static void WriteBothEndianUInt32(Span<byte> destination, uint value)
    {
        if (destination.Length < 8)
            throw new ArgumentException("Both-endian ISO field requires eight bytes.", nameof(destination));
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), value);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), value);
    }

    internal static string? SelectEmptyDirectorySourceName(string primaryName, IReadOnlyList<string> names)
    {
        if (names.Count == 1) return names[0];
        Match alias = Regex.Match(primaryName, @"~(?<n>[1-9][0-9]*)$");
        if (!alias.Success || !int.TryParse(alias.Groups["n"].Value, out int index) || names.Count < 2)
            return null;
        // Easy CD Creator's truncated directory collision family keeps a base
        // name followed by (1), (2), ... . Require the complete contiguous family
        // and common truncated prefix rather than picking an arbitrary sibling.
        var family = names.Select(name =>
        {
            Match suffix = Regex.Match(name, @"\((?<n>[1-9][0-9]*)\)$");
            int order = suffix.Success && int.TryParse(suffix.Groups["n"].Value, out int n) ? n + 1 : 1;
            return (Name: name, Order: order);
        }).OrderBy(item => item.Order).ToArray();
        if (!family.Select(item => item.Order).SequenceEqual(Enumerable.Range(1, family.Length)) ||
            family.Any(item => item.Name.Length != 64) ||
            family.Select(item => item.Name[..60]).Distinct(StringComparer.Ordinal).Count() != 1)
            return null;
        return index <= family.Length ? family[index - 1].Name : null;
    }

    internal static string NormalizeJolietName(string value, bool isDirectory, JolietNamingVariation? namingVariation = null)
    {
        string name = Regex.Replace(namingVariation?.TrimSpaces == true ? value.Trim() : value, @";\d+$", string.Empty);
        var builder = new StringBuilder(name.Length);
        for (int index = 0; index < name.Length; index++)
        {
            char ch = name[index];
            if (ch == '\0' && index == name.Length - 1 && !isDirectory && namingVariation?.PreserveSourceNullSuffix == true)
                builder.Append(ch);
            else if (ch is '/' or '\\' or '\0' || char.IsControl(ch))
                builder.Append('_');
            else
                builder.Append(ch);
        }

        string normalized = builder.ToString();
        if (normalized.Length == 0)
            normalized = isDirectory ? "_" : "FILE";

        // Preserve supplied identifiers, including formatter extensions beyond
        // the usual 64-character limit. DirectoryRecordLength enforces the real
        // byte-sized on-disc record limit; truncation here can merge siblings.
        int limit = namingVariation?.Shortening switch
        {
            JolietNameShortening.Limit64 => 64,
            JolietNameShortening.Limit65 => 65,
            JolietNameShortening.Preserve => int.MaxValue,
            _ => isDirectory ? 64 : int.MaxValue
        };
        return normalized.Length > limit ? normalized[..limit] : normalized;
    }

    private static void ReportIgnoredSupplementaryDescriptors(
        IReadOnlyDictionary<long, byte[]> metadata,
        List<string> warnings)
    {
        int count = metadata.Values.Count(sector =>
            sector.Length >= 7 && sector[0] == 2 &&
            sector[1] == (byte)'C' && sector[2] == (byte)'D' &&
            sector[3] == (byte)'0' && sector[4] == (byte)'0' && sector[5] == (byte)'1');

        if (count > 0)
        {
            warnings.Add(
                $"{count:N0} supplementary/Joliet volume descriptor(s) were preserved from DIC metadata. " +
                "Their directory/path-table sectors are not guessed during import; they can be synthesized later when a matched Joliet source tree supplies the missing names/casing.");
        }
    }



    private static bool IsAssociated(DicFileRecord file)
        => (file.Flags & IsoDirectoryRecordFlags.Associated) != 0;

    private static string BuildAssociatedSourceKey(DicFileRecord file)
    {
        string original = file.Path.Replace('\\', '/').Trim('/');
        return $"[Associated ISO records]/{original} @LBA {file.ExtentLba}";
    }

}



