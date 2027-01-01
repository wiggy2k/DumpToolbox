using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    public async Task<SkeletonInspectionResult> InspectAsync(
        string skeletonPath,
        string hashPath,
        CancellationToken cancellationToken = default)
    {
        return await InspectAsync(
            skeletonPath,
            hashPath,
            preparationProgress: null,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SkeletonInspectionResult> InspectAsync(
        string skeletonPath,
        string hashPath,
        IProgress<SkeletonInputPreparationProgress>? preparationProgress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(skeletonPath))
            throw new ArgumentException("Choose a skeleton file.", nameof(skeletonPath));
        if (string.IsNullOrWhiteSpace(hashPath))
            throw new ArgumentException("Choose the matching redumper .hash file.", nameof(hashPath));

        string skeleton = Path.GetFullPath(skeletonPath);
        string hash = Path.GetFullPath(hashPath);
        if (!File.Exists(skeleton))
            throw new FileNotFoundException("Skeleton file not found.", skeleton);
        if (!File.Exists(hash))
            throw new FileNotFoundException("Hash file not found.", hash);

        PreparedSkeletonInput prepared = await SkeletonInputMaterializer.PrepareAsync(
            skeleton,
            preparationProgress,
            cancellationToken).ConfigureAwait(false);

        IReadOnlyList<HashManifestEntry> manifest = await ReadHashManifestAsync(hash, cancellationToken);
        if (manifest.Count == 0)
            throw new InvalidOperationException("The hash file does not contain any valid SHA1/path entries.");

        await using var reader = await SkeletonImageReader.OpenAsync(prepared.Path, cancellationToken);
        IsoTree isoTree = await ReadIsoTreeAsync(reader, cancellationToken);
        long imageEndLba = checked((long)reader.BaseLba + reader.SectorCount);
        var inspectionWarnings = new List<string>();
        if (isoTree.VolumeSpaceSize > reader.SectorCount)
        {
            inspectionWarnings.Add(
                $"The filesystem declares {isoTree.VolumeSpaceSize:N0} sectors, but the skeleton contains only {reader.SectorCount:N0}. " +
                "The image may be incomplete; loading it does not establish that all declared data is available.");
        }
        int filesOutsideImage = isoTree.Files.Count(file => file.LogicalExtents.Any(extent =>
            extent.Length > 0 && (extent.Lba < reader.BaseLba ||
                (long)extent.Lba + DivideRoundUp(extent.Length, CookedSectorSize) > imageEndLba)));
        if (filesOutsideImage > 0)
        {
            inspectionWarnings.Add(
                $"{filesOutsideImage:N0} file record(s) extend partly or wholly outside the skeleton. " +
                "Their original directory records are preserved; missing bytes are not supplied or invented by this import.");
        }

        var byPath = new Dictionary<string, EntryBuilder>(StringComparer.OrdinalIgnoreCase);
        var nativePaths = isoTree.Files.Select(f => NormalizeIsoPath(f.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (IsoFileExtent file in isoTree.Files)
        {
            string path = NormalizeIsoPath(file.Path);
            string originalPath = path;
            if ((file.Flags & 0x04) != 0)
            {
                path += $" [associated LBA {file.Lba}]";
                while (nativePaths.Contains(path) || byPath.ContainsKey(path)) path += " [record]";
            }
            if (!byPath.TryGetValue(path, out EntryBuilder? current))
            {
                byPath[path] = new EntryBuilder(path, file.Lba, file.Length, SkeletonSpecialKind.None, true)
                    { IsoOriginalPath = originalPath, IsoFileFlags = file.Flags };
            }
            else
            {
                current.AddAlternateIsoRecord(file.Lba, file.Length);
                if (file.Length > current.DataLength)
                {
                    current.ExtentLba = file.Lba;
                    current.DataLength = file.Length;
                }
            }
        }

        var isoPaths = nativePaths;
        var associatedFamilies = byPath.Values.GroupBy(e => e.IsoOriginalPath!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Any(e => (e.IsoFileFlags & 4) != 0)).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var familyHashes = manifest.GroupBy(m => ResolveManifestPath(m.Path, isoPaths), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Sha1).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);
        var unmapped = new List<EntryBuilder>();
        foreach (HashManifestEntry item in manifest)
        {
            string manifestPath = ResolveManifestPath(item.Path, isoPaths);

            if (associatedFamilies.TryGetValue(manifestPath, out var family))
            {
                string[] hashes = familyHashes[manifestPath];
                foreach (var member in family)
                {
                    member.Sha1 = member.DataLength == 0 ? hashes.FirstOrDefault(h => h.Equals(EmptySha1, StringComparison.OrdinalIgnoreCase)) :
                        hashes.FirstOrDefault(h => !h.Equals(EmptySha1, StringComparison.OrdinalIgnoreCase));
                    member.RedumperSha1Candidates = hashes;
                    member.ManifestPath = item.Path;
                }
                if (!inspectionWarnings.Any(w => w.StartsWith($"Associated file '{manifestPath}' ", StringComparison.Ordinal)))
                    inspectionWarnings.Add($"Associated file '{manifestPath}' has {family.Length:N0} physical record(s) and {hashes.Length:N0} distinct native hash candidate(s). Records remain separate; matched source lengths and SHA-1 determine their hashes, independent of manifest order.");
                continue;
            }

            // Prefer an exact ISO filename match first. Only treat a trailing .XA as
            // redumper's alternate Form2 hash when no real file with that name exists.
            if (byPath.TryGetValue(manifestPath, out EntryBuilder? target))
            {
                target.Sha1 = item.Sha1;
                target.ManifestPath = item.Path;
                continue;
            }

            if (manifestPath.Equals("SYSTEM_AREA", StringComparison.OrdinalIgnoreCase) ||
                manifestPath.Equals("SYSTEM_AREA.XA", StringComparison.OrdinalIgnoreCase))
            {
                string key = manifestPath.ToUpperInvariant();
                byPath[key] = new EntryBuilder(key, (uint)reader.BaseLba,
                    SystemAreaSectors * CookedSectorSize, SkeletonSpecialKind.SystemArea, true)
                    { Sha1 = item.Sha1, ManifestPath = item.Path };
                continue;
            }

            if (manifestPath.EndsWith(".XA", StringComparison.OrdinalIgnoreCase))
            {
                string basePath = manifestPath[..^3];
                if (byPath.TryGetValue(basePath, out EntryBuilder? xaTarget))
                {
                    xaTarget.XaSha1 = item.Sha1;
                    xaTarget.XaManifestPath = item.Path;
                    continue;
                }
            }

            if (TryParseGapLba(manifestPath, out uint relativeGapLba))
            {
                bool gapXa = manifestPath.EndsWith(".XA", StringComparison.OrdinalIgnoreCase);
                string gapKey = gapXa ? manifestPath[..^3] : manifestPath;
                if (!byPath.TryGetValue(gapKey, out EntryBuilder? gapTarget))
                {
                    long absoluteGapLba = checked((long)reader.BaseLba + relativeGapLba);
                    // Redumper can hash an area-map gap beyond physical EOF as
                    // the empty stream when declared extents exceed the image.
                    // Preserve that manifest evidence without creating a region
                    // to read/write outside the image. Nonempty hashes still fail.
                    if (absoluteGapLba >= imageEndLba &&
                        item.Sha1.Equals(EmptySha1, StringComparison.OrdinalIgnoreCase))
                    {
                        unmapped.Add(new EntryBuilder(manifestPath, 0, 0,
                            SkeletonSpecialKind.UnmappedHashEntry, false)
                        {
                            Sha1 = item.Sha1,
                            ManifestPath = item.Path
                        });
                        inspectionWarnings.Add(
                            $"Manifest entry '{manifestPath}' has the empty-data SHA-1 and starts at LBA {absoluteGapLba:N0}, " +
                            $"at or beyond the skeleton end ({imageEndLba:N0}). It is retained as an unused hash entry; no gap data will be rebuilt there.");
                        continue;
                    }
                    if (absoluteGapLba < reader.BaseLba ||
                        absoluteGapLba >= imageEndLba ||
                        absoluteGapLba > uint.MaxValue)
                    {
                        throw new InvalidDataException(
                            $"Manifest GAP '{gapKey}' resolves to absolute LBA {absoluteGapLba:N0}, " +
                            $"outside skeleton range {reader.BaseLba:N0}-{imageEndLba - 1:N0}.");
                    }

                    uint gapLba = checked((uint)absoluteGapLba);
                    long gapLength = isoTree.GetGapPayloadLength(gapLba, CookedSectorSize);
                    gapTarget = new EntryBuilder(gapKey, gapLba, gapLength, SkeletonSpecialKind.Gap, true);
                    byPath[gapKey] = gapTarget;
                }

                if (gapXa)
                {
                    gapTarget.XaSha1 = item.Sha1;
                    gapTarget.XaManifestPath = item.Path;
                }
                else
                {
                    gapTarget.Sha1 = item.Sha1;
                    gapTarget.ManifestPath = item.Path;
                }
                continue;
            }

            var unknown = new EntryBuilder(manifestPath, 0, 0, SkeletonSpecialKind.UnmappedHashEntry, false)
            {
                Sha1 = item.Sha1,
                ManifestPath = item.Path
            };
            unmapped.Add(unknown);
        }

        SystemAreaLayout? layout = null;
        if (byPath.ContainsKey("SYSTEM_AREA.XA") || byPath.ContainsKey("SYSTEM_AREA"))
            layout = await ReadSystemAreaAsync(reader, cancellationToken).ConfigureAwait(false);

        string[] emptyFilesWithInferredSha1 = byPath.Values
            .Where(entry =>
                entry.SpecialKind == SkeletonSpecialKind.None &&
                entry.DataLength == 0 &&
                string.IsNullOrWhiteSpace(entry.Sha1))
            .Select(entry => entry.Path)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (string path in emptyFilesWithInferredSha1)
        {
            EntryBuilder entry = byPath[path];
            entry.Sha1 = EmptySha1;
            entry.Sha1WasInferredFromZeroLength = true;
        }

        var entries = byPath.Values
            .Concat(unmapped)
            .Select(b => MapSystemArea(b.ToEntry(), layout))
            .Select(entry => BoundRedumperFileToImage(entry, reader.BaseLba, reader.SectorCount))
            .OrderBy(e => e.SpecialKind == SkeletonSpecialKind.None ? 0 : 1)
            .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (SkeletonContentEntry entry in entries.Where(entry => entry.CanRestore && entry.IsoDeclaredDataLength is not null))
        {
            inspectionWarnings.Add(
                $"'{entry.Path}' declares {entry.IsoDeclaredDataLength:N0} bytes, but only {entry.DataLength:N0} fit in this image. " +
                "Only that stored prefix will be matched and restored, using its manifest SHA-1. The original directory length is unchanged; a complete-image target hash match is required.");
        }
        IReadOnlyList<string> filesMissingFromHashManifest = FindFilesMissingFromHashManifest(
            entries
                .Where(entry =>
                    entry.SpecialKind == SkeletonSpecialKind.None &&
                    !entry.Sha1WasInferredFromZeroLength)
                .Select(entry => entry.Path),
            manifest.Select(entry => entry.Path));

        ToastHybridRecoveryAssessment? toastHybridRecovery =
            await TryAssessToastHybridRecoveryAsync(reader, isoTree, entries, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<KnownGapRecoveryInfo> knownGapRecoveries =
            await TryCreateKnownGapRecoveriesAsync(reader, entries, cancellationToken).ConfigureAwait(false);
        knownGapRecoveries = await AddToastHybridGapRecoveriesAsync(
                reader,
                entries,
                toastHybridRecovery,
                knownGapRecoveries,
                cancellationToken)
            .ConfigureAwait(false);
        SubchannelEvidenceAnalysis subchannelEvidence =
            await AnalyzeCompanionSubchannelAsync(skeleton, entries, cancellationToken).ConfigureAwait(false);

        NeroSystemAreaRecoveryInfo? neroSystemAreaRecovery = null;
        KnownSystemAreaRecoveryInfo? knownSystemAreaRecovery = null;
        var neroRequirements = isoTree.NeroProjectRequirements.ToList();
        try
        {
            byte[] sector15 = await reader.ReadForm1SectorAsync(
                reader.BaseLba + SystemAreaSectors - 1,
                cancellationToken).ConfigureAwait(false);
            if (NeroNriDetector.TryParseSystemAreaRecord(
                    sector15,
                    out NeroNriDetector.SystemAreaRecord? systemAreaRecord) &&
                systemAreaRecord is not null &&
                !neroRequirements.Any(requirement =>
                    requirement.FileName.Equals(systemAreaRecord.FileName, StringComparison.OrdinalIgnoreCase) &&
                    requirement.ExtentLba == systemAreaRecord.ExtentLba &&
                    requirement.DataLength == systemAreaRecord.DataLength))
            {
                neroRequirements.Add(new NeroNriPayloadRequirement(
                    systemAreaRecord.FileName,
                    systemAreaRecord.ExtentLba,
                    systemAreaRecord.DataLength,
                    "valid Nero sector-15 record"));
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidOperationException)
        {
            // An unreadable system-area sector is not Nero evidence by itself.
        }

        var neroNriWarnings = new List<string>();
        foreach (NeroNriPayloadRequirement requirement in neroRequirements
                     .DistinctBy(item => (item.FileName.ToUpperInvariant(), item.ExtentLba, item.DataLength)))
        {
            bool payloadPresent = isoTree.NeroProjects.Any(project =>
                project.FileName.Equals(requirement.FileName, StringComparison.OrdinalIgnoreCase) &&
                project.Lba == requirement.ExtentLba &&
                project.DataLength == requirement.DataLength);
            if (!payloadPresent)
                payloadPresent = await HasNeroPayloadSignatureAsync(reader, requirement, cancellationToken).ConfigureAwait(false);

            if (!payloadPresent)
            {
                neroNriWarnings.Add(
                    $"{requirement.Evidence} requires Nero project '{requirement.FileName}' at LBA {requirement.ExtentLba:N0} " +
                    $"({requirement.DataLength:N0} bytes), but the skeleton does not contain a valid length-prefixed NeroISO payload there. " +
                    "The NRI payload cannot be generated; supply an exact source image or NRI file.");
            }
        }

        SkeletonContentEntry? systemArea = entries.FirstOrDefault(entry => entry.SpecialKind == SkeletonSpecialKind.SystemArea);
        if (layout is { XaMask: 0, Blank: true } && systemArea is { Path: "SYSTEM_AREA", IsZeroSystemArea: false, Sha1: { } expectedSystemAreaSha1 })
        {
            if (isoTree.NeroProject is { } neroProject)
            {
                neroSystemAreaRecovery = new NeroSystemAreaRecoveryInfo(
                    neroProject.FileName,
                    neroProject.Lba,
                    neroProject.DataLength,
                    neroProject.Signature,
                    expectedSystemAreaSha1.ToLowerInvariant());
            }
            else
            {
                if (toastHybridRecovery is not null)
                {
                    knownSystemAreaRecovery = TryBuildToastHybridSystemArea(
                        toastHybridRecovery,
                        reader.BaseLba,
                        expectedSystemAreaSha1);
                }
                knownSystemAreaRecovery ??= await TryCreateKnownSystemAreaRecoveryAsync(
                        reader,
                        isoTree.VolumeSpaceSize,
                        expectedSystemAreaSha1,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return new SkeletonInspectionResult(
            skeleton,
            hash,
            reader.Kind,
            reader.SectorSize,
            reader.BaseLba,
            reader.SectorCount,
            entries,
            isoTree.VolumeIdentifier,
            manifest.Count,
            unmapped.Count)
        {
            MaterializedSkeletonPath = prepared.WasMaterialized ? prepared.Path : null,
            SkeletonInputFormat = prepared.Format,
            FilesMissingFromHashManifest = filesMissingFromHashManifest,
            EmptyFilesWithInferredSha1 = emptyFilesWithInferredSha1,
            InspectionWarnings = inspectionWarnings,
            NeroSystemAreaRecovery = neroSystemAreaRecovery,
            KnownSystemAreaRecovery = knownSystemAreaRecovery,
            NeroNriWarnings = neroNriWarnings,
            KnownGapRecoveries = knownGapRecoveries,
            ToastHybridRecovery = toastHybridRecovery,
            GapSubchannelEvidence = subchannelEvidence.Evidence,
            SubchannelEvidenceWarnings = subchannelEvidence.Warnings
        };
    }

    private static async Task<bool> HasNeroPayloadSignatureAsync(
        SkeletonImageReader image,
        NeroNriPayloadRequirement requirement,
        CancellationToken cancellationToken)
    {
        if (requirement.DataLength < 8 ||
            requirement.ExtentLba < image.BaseLba ||
            requirement.ExtentLba >= image.BaseLba + image.SectorCount)
        {
            return false;
        }

        try
        {
            byte[] header = await image.ReadForm1BytesAsync(
                requirement.ExtentLba,
                Math.Min(requirement.DataLength, 256u),
                cancellationToken).ConfigureAwait(false);
            return NeroNriDetector.TryReadPayloadSignature(header, out _);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidOperationException)
        {
            return false;
        }
    }

    // Redumper concatenates each form in physical order, with separate SHA-1s.
    private sealed record SystemAreaLayout(ushort XaMask, byte[] Normal, byte[] Xa)
    {
        public bool Blank => !Normal.AsSpan().ContainsAnyExcept((byte)0);
    }

    private static async Task<SystemAreaLayout?> ReadSystemAreaAsync(
        SkeletonImageReader image, CancellationToken cancellationToken)
    {
        using var normal = new MemoryStream();
        using var xa = new MemoryStream();
        ushort mask = 0;
        for (int sector = 0; sector < SystemAreaSectors; sector++)
        {
            long lba = image.BaseLba + sector;
            if (image.Kind == SkeletonImageKind.Cooked2048)
            {
                normal.Write(await image.ReadForm1SectorAsync(lba, cancellationToken).ConfigureAwait(false));
                continue;
            }

            byte[] raw = await image.ReadRawSectorAsync(lba, cancellationToken).ConfigureAwait(false);
            if (!raw.AsSpan(0, SyncPattern.Length).SequenceEqual(SyncPattern) || raw[15] is not (1 or 2))
                return null;
            if (GetRawPayloadKind(raw) == RawSectorPayloadKind.Mode2Form2)
            {
                mask |= (ushort)(1 << sector);
                xa.Write(raw, 24, 2324);
            }
            else
                normal.Write(raw, raw[15] == 1 ? 16 : 24, CookedSectorSize);
        }
        return new SystemAreaLayout(mask, normal.ToArray(), xa.ToArray());
    }

    private static SkeletonContentEntry MapSystemArea(SkeletonContentEntry entry, SystemAreaLayout? layout)
    {
        if (entry.SpecialKind != SkeletonSpecialKind.SystemArea) return entry;
        bool xa = entry.Path == "SYSTEM_AREA.XA";
        if (layout is null)
        {
            if (xa && !entry.IsEmpty)
                throw new InvalidOperationException("Cannot identify the sector forms for SYSTEM_AREA.XA.");
            return entry;
        }
        if (!xa && layout.XaMask == 0) return entry;

        int length = xa ? layout.Xa.Length : layout.Normal.Length;
        ushort mask = xa ? layout.XaMask : (ushort)~layout.XaMask;
        if ((length == 0) != entry.IsEmpty)
            throw new InvalidOperationException($"{entry.Path} hash conflicts with the system-area sector forms.");
        return entry with
        {
            DataLength = length,
            ContainsMode2Form2 = xa,
            PhysicalSectorCount = System.Numerics.BitOperations.PopCount(mask),
            SystemAreaMask = mask,
            VerifiedZeroPayload = length > 0 && string.Equals(entry.Sha1,
                Convert.ToHexString(SHA1.HashData(new byte[length])), StringComparison.OrdinalIgnoreCase)
        };
    }

    private static string ResolveManifestPath(string path, IReadOnlySet<string> isoPaths)
    {
        string normalized = NormalizeManifestPath(path);
        bool HasTarget(string candidate) => isoPaths.Contains(candidate) ||
            (candidate.EndsWith(".XA", StringComparison.OrdinalIgnoreCase) &&
             isoPaths.Contains(candidate[..^3]));

        // Some redumper manifests include the ISO root identifier as a literal /0/.
        // Keep actual paths (including real directories named 0) authoritative.
        if (normalized.StartsWith("/0/", StringComparison.Ordinal) && !HasTarget(normalized))
        {
            string rootRelative = normalized[2..];
            if (HasTarget(rootRelative))
                return rootRelative;
        }
        return normalized;
    }
    internal static IReadOnlyList<string> FindFilesMissingFromHashManifest(
        IEnumerable<string> skeletonFilePaths,
        IEnumerable<string> manifestPaths)
    {
        var skeletonPaths = skeletonFilePaths.Select(NormalizeIsoPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var exactManifestPaths = manifestPaths
            .Select(path => ResolveManifestPath(path, skeletonPaths))
            .Where(path => path.StartsWith('/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return skeletonPaths
            .Select(NormalizeIsoPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => !exactManifestPaths.Contains(path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
