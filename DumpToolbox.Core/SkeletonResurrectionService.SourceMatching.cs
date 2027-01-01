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
    public Task<IReadOnlyDictionary<string, SkeletonSourceMatch>> MatchSourcesAsync(
        SkeletonInspectionResult inspection,
        string sourceDirectory,
        bool recursive,
        IProgress<SkeletonSourceScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => MatchSourcesAsync(inspection, sourceDirectory, recursive, false, progress, cancellationToken);

    public Task<IReadOnlyDictionary<string, SkeletonSourceMatch>> MatchSourcesAsync(
        SkeletonInspectionResult inspection,
        string sourceDirectory,
        bool recursive,
        bool forceRehash,
        IProgress<SkeletonSourceScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => MatchSourcesAsync(inspection, sourceDirectory, recursive, forceRehash, false, progress, cancellationToken);

    public Task<IReadOnlyDictionary<string, SkeletonSourceMatch>> MatchSourcesAsync(
        SkeletonInspectionResult inspection,
        string sourceDirectory,
        bool recursive,
        bool forceRehash,
        bool useHistoryDatabase,
        IProgress<SkeletonSourceScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Run the whole scan on the thread pool.  This is intentional even though the
        // inner file reads are asynchronous: directory enumeration, cache pruning and
        // hashing setup are synchronous and can otherwise execute on Avalonia's UI
        // thread before the first incomplete await.
        return Task.Run(
            () => MatchSourcesCoreAsync(
                inspection,
                sourceDirectory,
                recursive,
                forceRehash,
                useHistoryDatabase,
                progress,
                cancellationToken),
            cancellationToken);
    }

    private async Task<IReadOnlyDictionary<string, SkeletonSourceMatch>> MatchSourcesCoreAsync(
        SkeletonInspectionResult inspection,
        string sourceDirectory,
        bool recursive,
        bool forceRehash,
        bool useHistoryDatabase,
        IProgress<SkeletonSourceScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory))
            throw new ArgumentException("Choose a source-files folder.", nameof(sourceDirectory));

        string directory = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Source folder not found: {directory}");

        if (inspection.SourceKind == SkeletonSourceKind.DiscImageCreator)
            return MatchDicSources(inspection, directory, recursive, progress, cancellationToken);

        var expected = new Dictionary<string, List<(SkeletonContentEntry Entry, bool Xa)>>(StringComparer.OrdinalIgnoreCase);
        foreach (SkeletonContentEntry entry in inspection.Entries)
        {
            if (!entry.CanRestore)
                continue;

            // The canonical all-zero SYSTEM_AREA is satisfied by regenerating raw
            // sector protection data; it does not require an external source file.
            if (entry.SpecialKind == SkeletonSpecialKind.SystemArea &&
                (entry.IsZeroSystemArea ||
                 CanGenerateSystemArea(inspection)))
                continue;

            AddRedumperFileHashes(expected, entry);
            if (entry.SpecialKind != SkeletonSpecialKind.SystemArea &&
                !string.IsNullOrWhiteSpace(entry.XaSha1) && !entry.XaSha1.Equals(EmptySha1, StringComparison.OrdinalIgnoreCase))
                AddExpected(expected, entry.XaSha1, entry, true);
        }

        int requiredTargetCount = expected.Values
            .SelectMany(v => v)
            .Select(v => v.Entry.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        // Redumper's normal (non-.XA) hashes are over the exact logical file/gap
        // length.  If no XA/Form2 alternate hashes are present, file length is
        // therefore a completely safe and very cheap pre-filter.  XA hashes are
        // different because they contain 2324-byte Form2 payloads, so disable the
        // size filter for those dumps rather than making assumptions.
        bool hasXaTargets = inspection.Entries.Any(e =>
            e.CanRestore &&
            !string.IsNullOrWhiteSpace(e.XaSha1) &&
            !e.XaSha1.Equals(EmptySha1, StringComparison.OrdinalIgnoreCase));

        HashSet<long> expectedLengths = inspection.Entries
            .Where(e => e.CanRestore &&
                        !e.IsEmpty &&
                        !(e.SpecialKind == SkeletonSpecialKind.SystemArea &&
                          (e.IsZeroSystemArea ||
                           CanGenerateSystemArea(inspection))) &&
                        !string.IsNullOrWhiteSpace(e.Sha1) &&
                        e.DataLength > 0)
            .Select(e => e.DataLength)
            .ToHashSet();

        // Explicit SkeleTool source scans only need files whose logical lengths can satisfy
        // this skeleton. The global SHA-1 catalogue is populated independently in Settings.
        bool useLengthFilter = !hasXaTargets && expectedLengths.Count > 0;

        string cachePath = Path.Combine(directory, HashCacheFileName);
        Dictionary<string, HashCacheEntry> loadedCache = forceRehash
            ? new Dictionary<string, HashCacheEntry>(GetPathComparer())
            : await LoadHashCacheAsync(cachePath, cancellationToken).ConfigureAwait(false);

        // Start with the existing cache so a non-recursive scan does not discard
        // useful hashes previously collected from subdirectories. Dead entries are
        // pruned cheaply before the updated cache is written.
        var updatedCache = new ConcurrentDictionary<string, HashCacheEntry>(loadedCache, GetPathComparer());
        PruneMissingCacheEntries(directory, updatedCache);

        SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        FileInfo[] files = Directory.EnumerateFiles(directory, "*", option)
            .Select(path => new FileInfo(path))
            .Where(info => !PathsEqual(info.FullName, inspection.SkeletonPath) &&
                           !PathsEqual(info.FullName, inspection.EffectiveSkeletonPath) &&
                           !PathsEqual(info.FullName, inspection.HashPath) &&
                           !PathsEqual(info.FullName, cachePath))
            .ToArray();

        long totalBytes = files.Sum(info => info.Length);
        long bytesProcessed = 0;
        long bytesHashed = 0;
        int filesProcessed = 0;
        int filesHashed = 0;
        int filesSkipped = 0;
        int filesCached = 0;
        var matches = new ConcurrentDictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase);

        // Progress<T> created by Avalonia posts every Report call to the UI dispatcher.
        // Reporting once or twice for every tiny file can queue thousands of UI
        // callbacks and make Windows label the application as Not Responding even
        // though hashing is still making progress. Keep routine reports to ~10 Hz and
        // live match notifications to ~20 Hz; the final result refreshes every tree
        // entry so no match can be lost visually.
        long lastRoutineProgressTick = 0;
        long lastMatchProgressTick = 0;

        // A handful of concurrent readers removes much of the per-file open/close
        // latency on SSDs without creating the seek storm that an unbounded parallel
        // scan can cause on spinning disks.
        int hashWorkers = Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2));
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = hashWorkers
        };

        try
        {
            await Parallel.ForEachAsync(files, parallelOptions, async (file, ct) =>
            {
                ct.ThrowIfCancellationRequested();

                string relativePath = NormalizeCacheRelativePath(Path.GetRelativePath(directory, file.FullName));

                // If all manifest entries are already satisfied, avoid hashing the rest
                // of a large source tree. Work already in flight may finish naturally.
                bool allFound = requiredTargetCount > 0 && matches.Count >= requiredTargetCount;
                string? neroSignature = null;
                if (NeroNriDetector.CouldContainPayloadSignature(file.Length))
                    neroSignature = await TryReadStandaloneNeroSignatureAsync(file.FullName, ct).ConfigureAwait(false);

                bool skipForLength = useLengthFilter && !expectedLengths.Contains(file.Length) && neroSignature is null;
                bool skip = allFound || skipForLength;

                string? sha1 = null;

                if (!skip && !forceRehash &&
                    loadedCache.TryGetValue(relativePath, out HashCacheEntry? cachedEntry) &&
                    cachedEntry.Length == file.Length &&
                    cachedEntry.LastWriteUtcTicks == file.LastWriteTimeUtc.Ticks &&
                    IsSha1(cachedEntry.Sha1))
                {
                    sha1 = cachedEntry.Sha1.ToLowerInvariant();
                    Interlocked.Increment(ref filesCached);

                    // Keep metadata canonical even if an older cache used a different
                    // representation of the relative path.
                    updatedCache[relativePath] = new HashCacheEntry
                    {
                        RelativePath = relativePath,
                        Length = file.Length,
                        LastWriteUtcTicks = file.LastWriteTimeUtc.Ticks,
                        Sha1 = sha1
                    };
                }
                else if (!skip)
                {
                    sha1 = await CalculateSha1Async(file.FullName, ct);
                    Interlocked.Add(ref bytesHashed, file.Length);
                    Interlocked.Increment(ref filesHashed);
                    updatedCache[relativePath] = new HashCacheEntry
                    {
                        RelativePath = relativePath,
                        Length = file.Length,
                        LastWriteUtcTicks = file.LastWriteTimeUtc.Ticks,
                        Sha1 = sha1
                    };
                }
                else
                {
                    Interlocked.Increment(ref filesSkipped);

                    // A stale cache entry must never survive just because this
                    // particular manifest allowed us to skip hashing the file.
                    if (loadedCache.TryGetValue(relativePath, out HashCacheEntry? staleCachedEntry) &&
                        (staleCachedEntry.Length != file.Length || staleCachedEntry.LastWriteUtcTicks != file.LastWriteTimeUtc.Ticks))
                    {
                        updatedCache.TryRemove(relativePath, out _);
                    }
                }

                long processedBytesNow = Interlocked.Add(ref bytesProcessed, file.Length);
                int processedFilesNow = Interlocked.Increment(ref filesProcessed);
                long hashedBytesNow = Interlocked.Read(ref bytesHashed);
                int hashedFilesNow = Volatile.Read(ref filesHashed);
                int skippedFilesNow = Volatile.Read(ref filesSkipped);
                int cachedFilesNow = Volatile.Read(ref filesCached);

                if (sha1 is not null && neroSignature is not null)
                {
                    progress?.Report(new SkeletonSourceScanProgress(
                        processedFilesNow,
                        files.Length,
                        processedBytesNow,
                        totalBytes,
                        file.FullName,
                        BytesHashed: hashedBytesNow,
                        FilesHashed: hashedFilesNow,
                        FilesSkipped: skippedFilesNow,
                        FilesCached: cachedFilesNow,
                        DetectedNeroProject: $"{file.Name}: {neroSignature}, {file.Length:N0} bytes, SHA-1 {sha1}"));
                }

                if (sha1 is not null && expected.TryGetValue(sha1, out List<(SkeletonContentEntry Entry, bool Xa)>? targets))
                {
                    foreach ((SkeletonContentEntry entry, bool xa) in targets)
                    {
                        SkeletonContentEntry matchedEntry = !xa
                            ? ResolveRedumperEntryGeometryForSourceLength(entry, file.Length)
                            : entry;
                        if (!xa && matchedEntry.DataLength != file.Length)
                            continue;

                        var candidate = new SkeletonSourceMatch(matchedEntry, file.FullName, sha1,
                            xa || (entry.SystemAreaMask != 0 && entry.ContainsMode2Form2));
                        SkeletonSourceMatch selected = matches.AddOrUpdate(
                            entry.Path,
                            candidate,
                            (_, existing) =>
                            {
                                // A freshly hashed source file is stronger evidence than a
                                // reusable history-database sighting. This is particularly
                                // important when duplicate ISO9660 paths have different
                                // record lengths: older history may have been bound to the
                                // collapsed/default geometry, while matchedEntry above has
                                // just resolved the exact geometry from the current file length.
                                if (existing.MatchMethod.StartsWith("SHA-1 catalogue", StringComparison.OrdinalIgnoreCase))
                                    return candidate;

                                // Preserve the existing preference for a normal SHA-1 match
                                // over an XA alternate when both identify the same logical entry.
                                return existing.IsXa && !candidate.IsXa ? candidate : existing;
                            });

                        // Only announce the candidate if it actually became the selected
                        // match for this ISO entry.
                        if (string.Equals(selected.SourcePath, candidate.SourcePath, StringComparison.OrdinalIgnoreCase) &&
                            selected.IsXa == candidate.IsXa)
                        {
                            if (progress is not null && TryClaimProgressSlot(ref lastMatchProgressTick, 50))
                            {
                                progress.Report(new SkeletonSourceScanProgress(
                                    processedFilesNow,
                                    files.Length,
                                    processedBytesNow,
                                    totalBytes,
                                    file.FullName,
                                    entry.Path,
                                    file.FullName,
                                    candidate.IsXa,
                                    hashedBytesNow,
                                    hashedFilesNow,
                                    skippedFilesNow,
                                    cachedFilesNow));
                            }
                        }
                    }
                }

                if (progress is not null && TryClaimProgressSlot(ref lastRoutineProgressTick, 100))
                {
                    progress.Report(new SkeletonSourceScanProgress(
                        processedFilesNow,
                        files.Length,
                        processedBytesNow,
                        totalBytes,
                        file.FullName,
                        BytesHashed: hashedBytesNow,
                        FilesHashed: hashedFilesNow,
                        FilesSkipped: skippedFilesNow,
                        FilesCached: cachedFilesNow));
                }
            }).ConfigureAwait(false);

            progress?.Report(new SkeletonSourceScanProgress(
                Volatile.Read(ref filesProcessed),
                files.Length,
                Interlocked.Read(ref bytesProcessed),
                totalBytes,
                string.Empty,
                BytesHashed: Interlocked.Read(ref bytesHashed),
                FilesHashed: Volatile.Read(ref filesHashed),
                FilesSkipped: Volatile.Read(ref filesSkipped),
                FilesCached: Volatile.Read(ref filesCached)));
        }
        finally
        {
            // Cache persistence is best-effort: failure to update the acceleration
            // cache must never invalidate an otherwise successful source scan.
            await TrySaveHashCacheAsync(cachePath, updatedCache.Values, CancellationToken.None).ConfigureAwait(false);
        }

        return new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
    }


    public Task<IReadOnlyDictionary<string, SkeletonSourceMatch>> MatchSourceImageAsync(
        SkeletonInspectionResult inspection,
        string sourceImagePath,
        bool useHistoryDatabase,
        IProgress<SkeletonSourceScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            if (inspection.SourceKind != SkeletonSourceKind.Redumper)
                throw new InvalidOperationException("Direct source-image scanning is currently a Skeletool feature.");
            if (string.IsNullOrWhiteSpace(sourceImagePath) || !File.Exists(sourceImagePath))
                throw new FileNotFoundException("Source disc image not found.", sourceImagePath);

            var preparedSource = await SourceDiscImagePreparation.PrepareAsync(sourceImagePath, cancellationToken).ConfigureAwait(false);
            string imagePath = preparedSource.Path;
            await using SkeletonImageReader reader = await SkeletonImageReader.OpenAsync(imagePath, cancellationToken).ConfigureAwait(false);
            IsoTree tree;
            try
            {
                tree = await ReadIsoTreeAsync(reader, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or EndOfStreamException)
            {
                return await MatchUdfSourceImageAsync(
                    inspection,
                    imagePath,
                    progress,
                    cancellationToken).ConfigureAwait(false);
            }

            NeroNriDetector.SystemAreaRecord? sourceSystemArea = null;
            try
            {
                byte[] sector15 = await reader.ReadForm1SectorAsync(
                    reader.BaseLba + SystemAreaSectors - 1,
                    cancellationToken).ConfigureAwait(false);
                NeroNriDetector.TryParseSystemAreaRecord(sector15, out sourceSystemArea);
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidOperationException)
            {
                // A generic or unreadable system area is not Nero evidence.
            }
            IReadOnlyList<string> sourceNeroWarnings = await FindMissingNeroPayloadWarningsAsync(
                reader,
                tree,
                sourceSystemArea,
                cancellationToken).ConfigureAwait(false);
            foreach (string warning in sourceNeroWarnings)
            {
                progress?.Report(new SkeletonSourceScanProgress(
                    0,
                    tree.Files.Count,
                    0,
                    tree.Files.Sum(file => file.LogicalLength),
                    imagePath,
                    DetectedNeroProject: "WARNING: " + warning));
            }

            var expected = new Dictionary<string, List<(SkeletonContentEntry Entry, bool Xa)>>(StringComparer.OrdinalIgnoreCase);
            foreach (SkeletonContentEntry entry in inspection.Entries.Where(e => e.CanRestore && !e.IsEmpty))
            {
                // SYSTEM_AREA and GAP hashes describe fixed image regions rather than
                // ISO directory records. Scan those regions explicitly below so an
                // unrelated same-hash file can never satisfy a special entry.
                if (entry.SpecialKind is SkeletonSpecialKind.SystemArea or SkeletonSpecialKind.Gap)
                    continue;
                AddRedumperFileHashes(expected, entry);
                if (IsSha1(entry.XaSha1)) AddExpected(expected, entry.XaSha1!, entry, true);
            }

            var matches = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<IsoFileExtent> scanFiles = IncludeVerifiedNeroProjects(tree);
            var boundaryTargetsByDeclaredLength = inspection.Entries
                .Where(entry => entry.CanRestore && entry.IsoDeclaredDataLength is not null && IsSha1(entry.Sha1))
                .ToLookup(entry => entry.IsoDeclaredDataLength!.Value);
            SkeletonContentEntry[] specialEntries = inspection.Entries
                .Where(entry => entry.CanRestore &&
                                !entry.IsEmpty &&
                                entry.SpecialKind is SkeletonSpecialKind.SystemArea or SkeletonSpecialKind.Gap &&
                                IsSha1(entry.Sha1) &&
                                entry.DataLength > 0)
                .ToArray();
            int totalItems = scanFiles.Count + specialEntries.Length;
            long totalBytes = checked(scanFiles.Sum(f => f.LogicalLength) + specialEntries.Sum(entry => entry.DataLength));
            long processedBytes = 0;
            int processed = 0;

            foreach (IsoFileExtent file in scanFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<SkeletonSourceImageExtent> sourceExtents = ReadableSourcePrefix(
                    file.LogicalExtents, reader.BaseLba, reader.SectorCount);
                long sourceLength = sourceExtents.Sum(extent => extent.Length);
                string sha1;
                try
                {
                    if (sourceLength == 0 && file.LogicalLength > 0)
                        throw new EndOfStreamException("File starts outside source image.");
                    sha1 = await reader.CalculateForm1ExtentsSha1Async(
                        sourceExtents.Count == 0 ? file.LogicalExtents : sourceExtents,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or EndOfStreamException or OverflowException)
                {
                    processedBytes += file.LogicalLength; processed++;
                    progress?.Report(new SkeletonSourceScanProgress(processed, totalItems, processedBytes, totalBytes, file.Path, FilesSkipped: 1));
                    continue;
                }

                NeroProjectEntry? neroProject = tree.NeroProjects.FirstOrDefault(candidate =>
                    candidate.Lba == file.Lba &&
                    candidate.DataLength == file.LogicalLength &&
                    ("/" + candidate.FileName).Equals(file.Path, StringComparison.OrdinalIgnoreCase));
                if (neroProject is not null)
                {
                    progress?.Report(new SkeletonSourceScanProgress(
                        processed,
                        totalItems,
                        processedBytes,
                        totalBytes,
                        file.Path,
                        BytesHashed: processedBytes,
                        FilesHashed: processed,
                        DetectedNeroProject: $"{neroProject.FileName}: {neroProject.Signature}, {neroProject.DirectoryNamespaces}, LBA {neroProject.Lba:N0}, {neroProject.DataLength:N0} bytes, SHA-1 {sha1}"));
                }
                if (expected.TryGetValue(sha1, out List<(SkeletonContentEntry Entry, bool Xa)>? targets))
                {
                    foreach ((SkeletonContentEntry entry, bool xa) in targets)
                    {
                        // A normal ISO9660 file stream is Form1/user-data. XA alternate
                        // hashes require a raw 2324-byte Form2 payload and are therefore
                        // not claimed by this generic image-file reader.
                        if (xa) continue;
                        if ((entry.IsoFileFlags & 4) != (file.Flags & 4)) continue;
                        SkeletonContentEntry matchedEntry = ResolveRedumperEntryGeometryForSourceLength(entry, sourceLength);
                        if (matchedEntry.DataLength != sourceLength)
                            continue;
                        // Equal payload hashes do not imply equal file-end slack.
                        // Retain an exact pathname correspondence when a later
                        // duplicate contains the same logical bytes elsewhere.
                        if (matches.TryGetValue(entry.Path, out var previous) &&
                            string.Equals(previous.SourceRelativePath, entry.IsoOriginalPath ?? entry.Path, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(file.Path, entry.IsoOriginalPath ?? entry.Path, StringComparison.OrdinalIgnoreCase))
                            continue;
                        matches[entry.Path] = new SkeletonSourceMatch(matchedEntry, imagePath, sha1, false,
                            sourceLength < file.LogicalLength ? "ISO/BIN image stored file-prefix SHA1" : "ISO/BIN image logical file SHA1",
                            file.Path, file.Lba, sourceLength, SourceImageExtents: sourceExtents);
                        progress?.Report(new SkeletonSourceScanProgress(processed, totalItems, processedBytes, totalBytes,
                            file.Path, entry.Path, $"{imagePath}::{file.Path}", false));
                    }
                }

                // A complete donor can also supply a boundary-limited target's
                // prefix, but the prefix itself must match the native hash.
                foreach (SkeletonContentEntry entry in boundaryTargetsByDeclaredLength[file.LogicalLength]
                             .Where(entry => entry.DataLength < sourceLength && !matches.ContainsKey(entry.Path)))
                {
                    var prefix = ReadableSourcePrefix(file.LogicalExtents, reader.BaseLba, reader.SectorCount, entry.DataLength);
                    string prefixSha1 = await reader.CalculateForm1ExtentsSha1Async(prefix, cancellationToken).ConfigureAwait(false);
                    if (!prefixSha1.Equals(entry.Sha1, StringComparison.OrdinalIgnoreCase))
                        continue;
                    matches[entry.Path] = new SkeletonSourceMatch(entry, imagePath, prefixSha1, false,
                        "ISO/BIN image target-bounded file-prefix SHA1", file.Path, file.Lba, entry.DataLength,
                        SourceImageExtents: prefix);
                }

                processedBytes += file.LogicalLength; processed++;
                progress?.Report(new SkeletonSourceScanProgress(processed, totalItems, processedBytes, totalBytes, file.Path,
                    BytesHashed: processedBytes, FilesHashed: processed));
            }

            SystemAreaLayout? sourceArea = specialEntries.Any(e => e.SystemAreaMask != 0)
                ? await ReadSystemAreaAsync(reader, cancellationToken).ConfigureAwait(false)
                : null;
            foreach (SkeletonContentEntry entry in specialEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string displayPath = $"{imagePath}::{entry.Path}";
                if (entry.SystemAreaMask != 0)
                {
                    byte[]? payload = entry.ContainsMode2Form2 ? sourceArea?.Xa : sourceArea?.Normal;
                    bool matched = payload?.LongLength == entry.DataLength &&
                        Convert.ToHexString(SHA1.HashData(payload)).Equals(entry.Sha1, StringComparison.OrdinalIgnoreCase);
                    if (matched)
                        matches[entry.Path] = new SkeletonSourceMatch(entry, imagePath, entry.Sha1!,
                            entry.ContainsMode2Form2, "Raw image system-area payload SHA1", entry.Path,
                            SourceLength: entry.DataLength, GeneratedPayload: payload);
                    processedBytes += entry.DataLength;
                    processed++;
                    progress?.Report(new SkeletonSourceScanProgress(processed, totalItems, processedBytes, totalBytes,
                        entry.Path, matched ? entry.Path : null, matched ? displayPath : null, entry.ContainsMode2Form2));
                    continue;
                }

                string? sha1 = null;
                long zeroPaddingBytes = 0;
                try
                {
                    long imageEndLba = checked((long)reader.BaseLba + reader.SectorCount);
                    long availableBytes = checked((imageEndLba - entry.ExtentLba) * CookedSectorSize);
                    // Try short missing tails only for GAPs extending past donor EOF.
                    // The manifest SHA-1 must prove both the donor bytes and added zeros.
                    if (entry.SpecialKind == SkeletonSpecialKind.Gap &&
                        string.IsNullOrWhiteSpace(entry.XaSha1) &&
                        entry.ExtentLba >= reader.BaseLba && availableBytes > 0 &&
                        entry.DataLength > availableBytes &&
                        entry.DataLength - availableBytes <= 152L * CookedSectorSize &&
                        entry.DataLength % CookedSectorSize == 0)
                    {
                        zeroPaddingBytes = entry.DataLength - availableBytes;
                    }
                    sha1 = await CalculateSourceImageRegionSha1Async(
                        reader,
                        entry.ExtentLba,
                        entry.DataLength - zeroPaddingBytes,
                        cancellationToken,
                        zeroPaddingBytes).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or EndOfStreamException or OverflowException)
                {
                    // A differently laid-out pressing may not have this target region,
                    // or may store it in a sector mode that cannot satisfy the normal
                    // Form1 hash. It is simply not a match.
                }

                if (sha1 is not null && sha1.Equals(entry.Sha1, StringComparison.OrdinalIgnoreCase))
                {
                    var extents = new[] { new SkeletonSourceImageExtent(entry.ExtentLba, entry.DataLength - zeroPaddingBytes) };
                    string regionName = entry.SpecialKind == SkeletonSpecialKind.SystemArea
                        ? "SYSTEM_AREA"
                        : "GAP";
                    matches[entry.Path] = new SkeletonSourceMatch(
                        entry,
                        imagePath,
                        sha1,
                        false,
                        $"ISO/BIN image {regionName} logical payload SHA1" +
                            (zeroPaddingBytes > 0 ? $" + {zeroPaddingBytes / CookedSectorSize:N0} zero tail sectors" : ""),
                        entry.Path,
                        entry.ExtentLba,
                        entry.DataLength,
                        SourceImageExtents: extents,
                        SourceZeroPaddingBytes: zeroPaddingBytes);
                    progress?.Report(new SkeletonSourceScanProgress(
                        processed,
                        totalItems,
                        processedBytes,
                        totalBytes,
                        entry.Path,
                        entry.Path,
                        displayPath,
                        false));
                }
                else if (sha1 is not null && entry.SpecialKind == SkeletonSpecialKind.SystemArea)
                {
                    (byte[] Payload, string Description)? toastVariant =
                        await TryCreateToast25SystemAreaMarkerVariantAsync(
                            reader,
                            entry,
                            cancellationToken).ConfigureAwait(false);
                    if (toastVariant is not null)
                    {
                        string variantSha1 = Convert.ToHexString(
                            SHA1.HashData(toastVariant.Value.Payload)).ToLowerInvariant();
                        matches[entry.Path] = new SkeletonSourceMatch(
                            entry,
                            imagePath,
                            variantSha1,
                            false,
                            "ISO/BIN image Toast 2.5 SYSTEM_AREA marker variant SHA1",
                            toastVariant.Value.Description,
                            entry.ExtentLba,
                            entry.DataLength,
                            GeneratedPayload: toastVariant.Value.Payload);
                        progress?.Report(new SkeletonSourceScanProgress(
                            processed,
                            totalItems,
                            processedBytes,
                            totalBytes,
                            entry.Path,
                            entry.Path,
                            $"{displayPath} ({toastVariant.Value.Description})",
                            false));
                    }
                }

                processedBytes += entry.DataLength;
                processed++;
                progress?.Report(new SkeletonSourceScanProgress(
                    processed,
                    totalItems,
                    processedBytes,
                    totalBytes,
                    entry.Path,
                    BytesHashed: processedBytes,
                    FilesHashed: processed,
                    FilesSkipped: sha1 is null ? 1 : 0));
            }

            await RecoverCabinetImageSourcesAsync(inspection, imagePath, scanFiles, matches, progress,
                cancellationToken).ConfigureAwait(false);
            return (IReadOnlyDictionary<string, SkeletonSourceMatch>)matches;
        }, cancellationToken);

    private static async Task<(byte[] Payload, string Description)?>
        TryCreateToast25SystemAreaMarkerVariantAsync(
            SkeletonImageReader reader,
            SkeletonContentEntry entry,
            CancellationToken cancellationToken)
    {
        if (entry.ExtentLba != 0 ||
            entry.DataLength != SystemAreaSectors * CookedSectorSize ||
            !IsSha1(entry.Sha1))
        {
            return null;
        }

        byte[] source = await ReadSourceImageRegionAsync(
            reader,
            entry.ExtentLba,
            entry.DataLength,
            cancellationToken).ConfigureAwait(false);
        if (!IsToast25AppleSystemArea(source))
            return null;

        string description;
        if (source.AsSpan(1020, 4).SequenceEqual("MRKS"u8))
        {
            source.AsSpan(1020, 4).Clear();
            description = "Toast 2.5 Apple partition map; MRKS marker removed";
        }
        else if (IsAllZero(source.AsSpan(1020, 4)))
        {
            "MRKS"u8.CopyTo(source.AsSpan(1020, 4));
            description = "Toast 2.5 Apple partition map; MRKS marker added";
        }
        else
        {
            return null;
        }

        string actualSha1 = Convert.ToHexString(SHA1.HashData(source)).ToLowerInvariant();
        return actualSha1.Equals(entry.Sha1, StringComparison.OrdinalIgnoreCase)
            ? (source, description)
            : null;
    }

    private static bool IsToast25AppleSystemArea(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != SystemAreaSectors * CookedSectorSize ||
            !payload[..2].SequenceEqual("ER"u8) ||
            BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2)) != 512)
        {
            return false;
        }

        ReadOnlySpan<byte> partitionMap = payload.Slice(512, 512);
        ReadOnlySpan<byte> hfsPartition = payload.Slice(1024, 512);
        return partitionMap[..2].SequenceEqual("PM"u8) &&
               BinaryPrimitives.ReadUInt32BigEndian(partitionMap.Slice(4, 4)) == 2 &&
               BinaryPrimitives.ReadUInt32BigEndian(partitionMap.Slice(8, 4)) == 1 &&
               BinaryPrimitives.ReadUInt32BigEndian(partitionMap.Slice(12, 4)) == 2 &&
               ReadAsciiField(partitionMap.Slice(16, 32)).Equals("MRKS", StringComparison.Ordinal) &&
               ReadAsciiField(partitionMap.Slice(48, 32)).Equals("Apple_partition_map", StringComparison.Ordinal) &&
               hfsPartition[..2].SequenceEqual("PM"u8) &&
               BinaryPrimitives.ReadUInt32BigEndian(hfsPartition.Slice(4, 4)) == 2 &&
               BinaryPrimitives.ReadUInt32BigEndian(hfsPartition.Slice(8, 4)) > 2 &&
               BinaryPrimitives.ReadUInt32BigEndian(hfsPartition.Slice(12, 4)) > 0 &&
               ReadAsciiField(hfsPartition.Slice(16, 32)).Equals("TOAST 2.5 Partition", StringComparison.Ordinal) &&
               ReadAsciiField(hfsPartition.Slice(48, 32)).Equals("Apple_HFS", StringComparison.Ordinal);
    }

    private static string ReadAsciiField(ReadOnlySpan<byte> field)
    {
        int length = field.IndexOf((byte)0);
        if (length < 0)
            length = field.Length;
        return Encoding.ASCII.GetString(field[..length]).TrimEnd(' ');
    }

    private static bool IsAllZero(ReadOnlySpan<byte> payload)
    {
        foreach (byte value in payload)
        {
            if (value != 0)
                return false;
        }
        return true;
    }

    private static async Task<byte[]> ReadSourceImageRegionAsync(
        SkeletonImageReader reader,
        long startLba,
        long byteLength,
        CancellationToken cancellationToken)
    {
        if (byteLength <= 0 || byteLength > int.MaxValue)
            throw new InvalidOperationException("Image region length must be positive and fit in memory.");

        byte[] payload = new byte[checked((int)byteLength)];
        int written = 0;
        long lba = startLba;
        while (written < payload.Length)
        {
            byte[] sector = await reader.ReadForm1SectorAsync(lba, cancellationToken).ConfigureAwait(false);
            int count = Math.Min(sector.Length, payload.Length - written);
            sector.AsSpan(0, count).CopyTo(payload.AsSpan(written, count));
            written += count;
            lba++;
        }
        return payload;
    }

    private static async Task<string> CalculateSourceImageRegionSha1Async(
        SkeletonImageReader reader,
        long startLba,
        long byteLength,
        CancellationToken cancellationToken,
        long zeroPaddingBytes = 0)
    {
        if (byteLength <= 0)
            throw new InvalidOperationException("Image region length must be positive.");

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        long remaining = byteLength;
        long lba = startLba;
        while (remaining > 0)
        {
            byte[] sector = await reader.ReadForm1SectorAsync(lba, cancellationToken).ConfigureAwait(false);
            int count = checked((int)Math.Min((long)sector.Length, remaining));
            hash.AppendData(sector, 0, count);
            remaining -= count;
            lba++;
        }

        byte[] zeros = new byte[CookedSectorSize];
        while (zeroPaddingBytes > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min(zeroPaddingBytes, zeros.Length);
            hash.AppendData(zeros, 0, count);
            zeroPaddingBytes -= count;
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    internal static async Task<string?> TryReadStandaloneNeroSignatureAsync(
        string path,
        CancellationToken cancellationToken)
    {
        byte[] header = new byte[256];
        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            header.Length,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        int read = await stream.ReadAsync(header, cancellationToken).ConfigureAwait(false);
        return NeroNriDetector.TryReadPayloadSignature(header.AsSpan(0, read), out string signature)
            ? signature
            : null;
    }


    private static IReadOnlyDictionary<string, SkeletonSourceMatch> MatchDicSources(
        SkeletonInspectionResult inspection,
        string directory,
        bool recursive,
        IProgress<SkeletonSourceScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        _ = recursive; // DIC mode always scans all descendants; retained for API compatibility.

        JolietNamingProfile? masteringNamingProfile = JolietNamingRuleService.ResolveForInspection(inspection, out var masteringIdentity, out _);
        bool primaryOnlyNamespace = HasCompletePrimaryOnlyNamespace(inspection);
        var ordinalPolicy = HexOrdinalWriterPolicy(masteringIdentity);
        string ordinalMatchMethod = ordinalPolicy.AllowShortPrefix
            ? "DICSimulator NATIVE_WIDTH_HEX_ORDINAL_PATH_CHAIN"
            : "DICSimulator PREFIX3_HEX_ORDINAL_PATH_CHAIN";

        // DIC source matching is intentionally strict.  Only the primary ISO9660
        // relative path/filename and exact byte length are used.  Matching is
        // case-insensitive and path separators are normalised, but there are no
        // 8.3 aliases, prefix guesses, timestamp tie-breakers, or size-only fallbacks.
        SearchOption option = SearchOption.AllDirectories;
        var excluded = new HashSet<string>(GetPathComparer());
        excluded.Add(Path.GetFullPath(inspection.SkeletonPath));
        excluded.Add(Path.GetFullPath(inspection.EffectiveSkeletonPath));
        if (!string.IsNullOrWhiteSpace(inspection.HashPath))
            excluded.Add(Path.GetFullPath(inspection.HashPath));
        if (inspection.CompanionPaths is not null)
        {
            foreach (string path in inspection.CompanionPaths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    excluded.Add(Path.GetFullPath(path));
            }
        }
        excluded.Add(Path.Combine(directory, HashCacheFileName));

        IsoExtractionManifest? extractorManifest = IsoExtractionManifestService.TryLoad(directory);
        bool extractorManifestMatches = extractorManifest is not null &&
            IsoExtractionManifestService.MatchesInspection(extractorManifest, inspection, out _);
        bool extractorManifestPayloadOnly = extractorManifest is not null &&
            !extractorManifestMatches &&
            IsoExtractionManifestService.IsPayloadOnlyCompatible(extractorManifest, inspection, out _);

        var requiredForkSizes = inspection.Entries.Where(entry => entry.RequiresSource && (entry.IsoFileFlags & 4) != 0)
            .Select(entry => entry.DataLength).ToHashSet();
        FileInfo[] files = Directory.EnumerateFiles(directory, "*", option)
            .Select(path => new FileInfo(path))
            .Where(info => !excluded.Contains(Path.GetFullPath(info.FullName)))
            .Where(info =>
            {
                string relative = Path.GetRelativePath(directory, info.FullName).Replace('\\', '/');
                // The NRI payload signature and exact size are validated below;
                // its private extraction filename supplies no disc geometry.
                return !relative.StartsWith(IsoExtractionManifestService.PrivateDirectoryName + "/", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith(IsoExtractionManifestService.PrivateDirectoryName + "/nero/", StringComparison.OrdinalIgnoreCase) &&
                    info.Extension.Equals(".nri", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith(IsoExtractionManifestService.PrivateDirectoryName + "/files/", StringComparison.OrdinalIgnoreCase) &&
                    requiredForkSizes.Contains(info.Length) && IsClassicResourceFork(info.FullName);
            })
            .ToArray();

        var bySizeAndPath = new Dictionary<string, List<FileInfo>>(StringComparer.OrdinalIgnoreCase);
        var bySize = new Dictionary<long, List<FileInfo>>();
        var relativePaths = new Dictionary<string, string>(GetPathComparer());
        foreach (FileInfo file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relativePath = NormalizeDicRelativePath(Path.GetRelativePath(directory, file.FullName));
            relativePaths[file.FullName] = relativePath;
            string key = DicPathSizeKey(relativePath, file.Length);
            AddCandidate(bySizeAndPath, key, file);
            if (!bySize.TryGetValue(file.Length, out List<FileInfo>? sameSize))
                bySize[file.Length] = sameSize = new List<FileInfo>();
            sameSize.Add(file);
        }

        SkeletonContentEntry[] requiredEntries = inspection.Entries
            .Where(e => e.CanRestore && e.RequiresSource && !e.IsEmpty)
            .ToArray();
        var matches = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase);

        // Reuse a matched source payload only for aliases that explicitly share the same physical extent.
        var sourceClaims = new Dictionary<string, HashSet<uint>>(GetPathComparer());
        var identicalPayloadComparisons = new Dictionary<string, bool>(StringComparer.Ordinal);

        bool SourcePayloadsAreIdentical(FileInfo first, FileInfo second)
        {
            string firstPath = Path.GetFullPath(first.FullName);
            string secondPath = Path.GetFullPath(second.FullName);
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (firstPath.Equals(secondPath, pathComparison))
                return true;

            StringComparer pathOrder = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            string key = pathOrder.Compare(firstPath, secondPath) <= 0
                ? firstPath + "\0" + secondPath
                : secondPath + "\0" + firstPath;
            if (!identicalPayloadComparisons.TryGetValue(key, out bool identical))
            {
                identical = DicSourceFilesHaveIdenticalPayloads(firstPath, secondPath, cancellationToken);
                identicalPayloadComparisons[key] = identical;
            }
            return identical;
        }

        bool SourceAvailableForEntry(FileInfo source, SkeletonContentEntry target)
        {
            string key = Path.GetFullPath(source.FullName);
            return !sourceClaims.TryGetValue(key, out HashSet<uint>? extents) || extents.Contains(target.ExtentLba);
        }

        void ClaimSource(FileInfo source, SkeletonContentEntry target)
        {
            string key = Path.GetFullPath(source.FullName);
            if (!sourceClaims.TryGetValue(key, out HashSet<uint>? extents))
                sourceClaims[key] = extents = new HashSet<uint>();
            extents.Add(target.ExtentLba);
        }

        string GetPrimaryIsoParent(SkeletonContentEntry entry)
        {
            string primaryPath = !string.IsNullOrWhiteSpace(entry.IsoOriginalPath)
                ? entry.IsoOriginalPath!
                : entry.Path;
            return GetDicParentPath(NormalizeDicRelativePath(primaryPath)).ToUpperInvariant();
        }

        bool HasUniqueLiteralLevel1Identity(FileInfo source)
        {
            string relative = relativePaths[source.FullName];
            string[] components = relative.Split('/');
            if (!primaryOnlyNamespace && components.Where((component, index) => !JolietNameProjection.ToIsoLevel1(
                    component, index == components.Length - 1).Equals(component, StringComparison.OrdinalIgnoreCase)).Any())
                return false;

            // A literal 8.3 sibling with its own unique exact record is not evidence
            // of a collision merely because its name also resembles an _N alias.
            // Check the complete sets, before source claims can shrink either side.
            return bySizeAndPath[DicPathSizeKey(relative, source.Length)].Count == 1 &&
                requiredEntries.Count(other => (other.IsoFileFlags & 0x04) == 0 &&
                    other.DataLength == source.Length && GetDicEntryAliases(other)
                        .Any(alias => NormalizeDicRelativePath(alias).Equals(relative, StringComparison.OrdinalIgnoreCase))) == 1;
        }

        bool TryResolveLevel1CollisionFamilyByRank(SkeletonContentEntry target, out FileInfo? selected)
        {
            selected = null;
            if ((target.IsoFileFlags & 0x04) != 0 || target.SpecialKind != SkeletonSpecialKind.None)
                return false;

            string targetParent = GetPrimaryIsoParent(target);
            SkeletonContentEntry[] targetFamily = requiredEntries
                .Where(entry => entry.SpecialKind == SkeletonSpecialKind.None)
                .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
                .Where(entry => GetPrimaryIsoParent(entry).Equals(targetParent, StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => entry.ExtentLba)
                .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Path, StringComparer.Ordinal)
                .ToArray();

            if (targetFamily.Length < 4 ||
                targetFamily.Select(entry => entry.ExtentLba).Distinct().Count() != targetFamily.Length)
                return false;

            int targetRank = Array.FindIndex(targetFamily, entry => ReferenceEquals(entry, target) ||
                entry.Path.Equals(target.Path, StringComparison.OrdinalIgnoreCase));
            if (targetRank < 0)
                return false;

            var qualifyingGroups = new List<FileInfo[]>();
            foreach (IGrouping<string, FileInfo> sourceParentGroup in files
                         .Where(file => relativePaths.TryGetValue(file.FullName, out string? relative) &&
                                        JolietParentProjectsToIsoParent(GetDicParentPath(relative), targetParent))
                         .GroupBy(file => GetDicParentPath(relativePaths[file.FullName]), StringComparer.OrdinalIgnoreCase))
            {
                FileInfo[] sourceFamily = sourceParentGroup
                    .OrderBy(file => GetDicFilename(relativePaths[file.FullName]), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(file => GetDicFilename(relativePaths[file.FullName]), StringComparer.Ordinal)
                    .ToArray();
                if (sourceFamily.Length != targetFamily.Length)
                    continue;

                string[] projectedLeaves = sourceFamily
                    .Select(file => JolietNameProjection.ToIsoLevel1(GetDicFilename(relativePaths[file.FullName]), true))
                    .ToArray();
                bool hasLevel1Collision = projectedLeaves
                    .GroupBy(leaf => leaf, StringComparer.OrdinalIgnoreCase)
                    .Any(group => group.Count() > 1);
                if (!hasLevel1Collision)
                    continue;

                // The allocator sequence may span mixed file sizes.  Before trusting rank,
                // require the entire source/target sibling sequence to agree on exact lengths.
                // Size is therefore corroborating evidence for every predicted pair rather than
                // a boundary that incorrectly splits one allocator run into separate families.
                if (!sourceFamily.Select((file, i) => file.Length == targetFamily[i].DataLength).All(equal => equal))
                    continue;

                var anchorRanks = new List<int>();
                var mismatchRanks = new List<int>();
                for (int i = 0; i < sourceFamily.Length; i++)
                {
                    string targetLeaf = StripIsoVersionForMatching(GetDicFilename(
                        !string.IsNullOrWhiteSpace(targetFamily[i].IsoOriginalPath)
                            ? targetFamily[i].IsoOriginalPath!
                            : targetFamily[i].Path));
                    if (projectedLeaves[i].Equals(targetLeaf, StringComparison.OrdinalIgnoreCase))
                        anchorRanks.Add(i);
                    else
                        mismatchRanks.Add(i);
                }

                // Require independent direct-projection anchors on both sides of the
                // displaced run.  This proves the lexical/extent rank relationship locally
                // and prevents an unbracketed collision at one edge from becoming an
                // extrapolation rule.
                if (anchorRanks.Count < 2 || mismatchRanks.Count == 0 ||
                    !anchorRanks.Any(rank => rank < mismatchRanks[0]) ||
                    !anchorRanks.Any(rank => rank > mismatchRanks[^1]))
                    continue;

                qualifyingGroups.Add(sourceFamily);
            }

            if (qualifyingGroups.Count != 1)
                return false;

            FileInfo candidate = qualifyingGroups[0][targetRank];
            if (!SourceAvailableForEntry(candidate, target))
                return false;
            if (target.RecordingTime is DateTimeOffset timestamp &&
                !SourceTimestampMatchesDicRecordingTime(candidate, timestamp))
            {
                // Timestamp is allowed to reject a rank prediction, but never to create it.
                return false;
            }

            selected = candidate;
            return true;
        }

        Dictionary<string, string> BuildProvenParentMap()
            => BuildDicProvenParentMap(matches.Values, relativePaths);

        int processedEntries = 0;
        long lastProgressTick = 0;

        progress?.Report(new SkeletonSourceScanProgress(
            0,
            requiredEntries.Length,
            0,
            requiredEntries.Length,
            string.Empty));

        SkeletonContentEntry[] ordinaryPositiveEntries = requiredEntries
            .Where(entry => entry.SpecialKind == SkeletonSpecialKind.None)
            .Where(entry => (entry.IsoFileFlags & 0x02) == 0)
            .Where(entry => entry.DataLength > 0)
            .ToArray();
        bool narrowJolietWarningSignature = ordinaryPositiveEntries.Length == 1 &&
            ordinaryPositiveEntries[0].DataLength == JolietCdWarningTemplate.Length &&
            GetDicEntryAliases(ordinaryPositiveEntries[0])
                .Any(path => NormalizeDicRelativePath(path).Equals("JOLIETCD.TXT", StringComparison.OrdinalIgnoreCase)) &&
            SkeletonHasJolietDescriptor(inspection);

        foreach (SkeletonContentEntry entry in requiredEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileInfo? selected = null;
            string matchMethod = "ISO9660 exact relative path+filename+size";

            if (entry.SpecialKind == SkeletonSpecialKind.NeroProject && bySize.TryGetValue(entry.DataLength, out var nriFiles))
            {
                var candidates = nriFiles.Where(file =>
                {
                    using var stream = File.OpenRead(file.FullName);
                    var header = new byte[Math.Min(256, checked((int)Math.Min(file.Length, 256)))];
                    stream.ReadExactly(header);
                    return NeroNriDetector.TryReadPayloadSignature(header, out _);
                }).ToArray();
                if (candidates.Length == 1)
                {
                    selected = candidates[0];
                    matchMethod = "Nero NRI signature + unique exact payload length";
                }
            }

            if (narrowJolietWarningSignature &&
                ReferenceEquals(entry, ordinaryPositiveEntries[0]) &&
                !files.Any(file =>
                    file.Length == entry.DataLength &&
                    relativePaths.TryGetValue(file.FullName, out string? relative) &&
                    NormalizeDicRelativePath(relative).Equals("JOLIETCD.TXT", StringComparison.OrdinalIgnoreCase)))
            {
                matches[entry.Path] = new SkeletonSourceMatch(
                    entry,
                    "<generated:JOLIETCD.TXT>",
                    string.Empty,
                    false,
                    "Deterministic primary-only Joliet warning template",
                    "JOLIETCD.TXT",
                    SourceLength: JolietCdWarningTemplate.Length,
                    GeneratedPayload: JolietCdWarningTemplate);
                processedEntries++;
                continue;
            }

            if ((extractorManifestMatches || extractorManifestPayloadOnly) && extractorManifest is not null)
            {
                string expectedIsoPath = NormalizeDicRelativePath(entry.IsoOriginalPath ?? entry.Path);

                // The ISO Extractor keeps duplicate/associated records under its private
                // .dumptoolbox_iso_records directory and describes their original ISO
                // identity in the manifest.  Never treat that directory as a loose source
                // tree: resolve it through manifest evidence instead.
                IsoExtractionManifestFile[] compatibleManifestRecords = extractorManifest.Files
                    .Where(record => NormalizeDicRelativePath(
                            !string.IsNullOrWhiteSpace(record.UdfPath) ? record.UdfPath : record.IsoPath)
                        .Equals(expectedIsoPath, StringComparison.OrdinalIgnoreCase))
                    .Where(record => record.DataLength == entry.DataLength)
                    .Where(record => !extractorManifest.HasUdf
                        ? record.FileFlags == entry.IsoFileFlags
                        : (entry.IsoFileFlags & 0x7E) == 0)
                    .ToArray();

                IsoExtractionManifestFile[] manifestMatches = extractorManifestMatches && entry.IsoRecordExtentLba is uint recordLba
                    ? compatibleManifestRecords.Where(record => record.ExtentLba == recordLba).ToArray()
                    : Array.Empty<IsoExtractionManifestFile>();

                // Full-identity mode may prefer exact extractor LBA evidence.  Payload-only
                // mode explicitly ignores extractor geometry and accepts only one unique
                // manifest record by DIC ISO path + exact size + flags.
                IsoExtractionManifestFile? manifestRecord = extractorManifestMatches && manifestMatches.Length == 1
                    ? manifestMatches[0]
                    : compatibleManifestRecords.Length == 1
                        ? compatibleManifestRecords[0]
                        : null;

                if (manifestRecord is not null &&
                    !(entry.ContainsMode2Form2 && extractorManifest.SourceSectorSize == CookedSectorSize))
                {
                    string manifestPath = Path.GetFullPath(Path.Combine(directory, manifestRecord.ExtractedRelativePath));
                    if (File.Exists(manifestPath) && new FileInfo(manifestPath).Length == entry.DataLength)
                    {
                        selected = new FileInfo(manifestPath);
                        bool exactRecord = extractorManifestMatches && entry.IsoRecordExtentLba is uint exactLba && manifestRecord.ExtentLba == exactLba;
                        string namespaceEvidence = extractorManifest.Version >= 2 && !string.IsNullOrWhiteSpace(manifestRecord.JolietPath)
                            ? $"; mapped Joliet path '{manifestRecord.JolietPath}'"
                            : string.Empty;
                        if (extractorManifestPayloadOnly)
                        {
                            matchMethod = extractorManifest.HasUdf
                                ? "DumpToolbox ISO Extractor manifest — payload-only UDF file by path+size"
                                : (entry.IsoFileFlags & 0x04) != 0
                                ? "DumpToolbox ISO Extractor manifest — payload-only Associated record by path+size+flags"
                                : "DumpToolbox ISO Extractor manifest — payload-only ISO record by path+size+flags";
                        }
                        else
                        {
                            matchMethod = (entry.IsoFileFlags & 0x04) != 0
                                ? exactRecord
                                    ? "DumpToolbox ISO Extractor manifest — exact Associated record"
                                    : "DumpToolbox ISO Extractor manifest — unique Associated record by path+size+flags"
                                : exactRecord
                                    ? "DumpToolbox ISO Extractor manifest — exact ISO record"
                                    : "DumpToolbox ISO Extractor manifest — unique ISO record by path+size+flags";
                        }
                        matchMethod += namespaceEvidence;
                    }
                }
            }

            if (selected is null && entry.SpecialKind == SkeletonSpecialKind.None &&
                entry.IsoOriginalPath?.Replace('\\', '/').EndsWith('/') == true)
            {
                // Match the extractor's host-safe empty-name placeholder by the
                // logged parent path and exact size; no source extent is consulted.
                var candidates = GetDicEntryAliases(entry)
                    .Where(alias => alias.Replace('\\', '/').EndsWith('/'))
                    .SelectMany(alias => new[] { alias + "_", alias + ".", alias + ".." })
                    .SelectMany(path => bySizeAndPath.TryGetValue(DicPathSizeKey(path, entry.DataLength), out var found) ? found : [])
                    .Where(file => SourceAvailableForEntry(file, entry))
                    .DistinctBy(file => file.FullName, GetPathComparer()).ToArray();
                if (candidates.Length == 1 || candidates.Length > 1 && candidates.Skip(1).All(file => SourcePayloadsAreIdentical(candidates[0], file)))
                {
                    selected = candidates[0];
                    matchMethod = "ISO empty filename host placeholder + exact parent path and size";
                }
            }

            if (selected is null && (entry.IsoFileFlags & 0x04) != 0 &&
                bySize.TryGetValue(entry.DataLength, out var resourceSizeCandidates))
            {
                var allForks = resourceSizeCandidates.Where(file => IsClassicResourceFork(file.FullName)).ToArray();
                var forks = allForks.Where(file => SourceAvailableForEntry(file, entry)).ToArray();
                var ownerNames = GetDicEntryAliases(entry).Select(GetDicFilename).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var namedForks = forks.Where(file =>
                {
                    if (!Path.GetRelativePath(directory, file.FullName).Replace('\\', '/').StartsWith(
                        IsoExtractionManifestService.PrivateDirectoryName + "/files/", StringComparison.OrdinalIgnoreCase)) return false;
                    // Only the retained leaf name is used. Directory offsets and LBA
                    // values in the extraction envelope are deliberately ignored.
                    var leaf = Regex.Match(file.Name, @"^(?:DIR_\d+_OFF_\d+_)?LBA_\d+_FLAGS_04_(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    return leaf.Success && ownerNames.Contains(DiscExtractionHostNames.Decode(leaf.Groups[1].Value)) &&
                        (entry.RecordingTime is not DateTimeOffset timestamp || SourceTimestampMatchesDicRecordingTime(file, timestamp));
                }).ToArray();
                if (namedForks.Length == 1)
                { selected = namedForks[0]; matchMethod = "ISO Associated retained filename + exact size and timestamp + validated resource fork (no source geometry)"; }
                else if (forks.Length == 1 && requiredEntries.Count(e => (e.IsoFileFlags & 0x04) != 0 && e.DataLength == entry.DataLength) == 1)
                { selected = forks[0]; matchMethod = "ISO Associated record + exact unique size + validated classic resource fork"; }
                else if (entry.RecordingTime is DateTimeOffset forkTime)
                {
                    var timed = forks.Where(file => SourceTimestampMatchesDicRecordingTime(file, forkTime)).ToArray();
                    if (timed.Length == 1 && requiredEntries.Count(other => (other.IsoFileFlags & 0x04) != 0 &&
                        other.DataLength == entry.DataLength && other.RecordingTime is DateTimeOffset otherTime &&
                        SourceTimestampMatchesDicRecordingTime(timed[0], otherTime)) == 1)
                    { selected = timed[0]; matchMethod = "ISO Associated record + exact size + mutually unique recording timestamp + validated classic resource fork"; }
                }
                if (selected is null && forks.Length > 0 && allForks.Length > 1 &&
                    allForks.Skip(1).All(file => SourcePayloadsAreIdentical(allForks[0], file)))
                {
                    selected = forks[0];
                    matchMethod = "ISO Associated record + exact size + validated byte-equivalent resource forks";
                }
            }
            if (selected is null && (entry.IsoFileFlags & 0x04) == 0)
            foreach (string alias in GetDicEntryAliases(entry))
            {
                string expectedPath = NormalizeDicRelativePath(alias);
                string expectedName = GetDicFilename(expectedPath);
                string key = DicPathSizeKey(expectedPath, entry.DataLength);

                if (!bySizeAndPath.TryGetValue(key, out List<FileInfo>? candidates))
                    continue;

                FileInfo[] exact = candidates
                    .Where(candidate => SourceAvailableForEntry(candidate, entry))
                    .Where(candidate => DiscExtractionHostNames.Decode(candidate.Name).Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(group => group.First())
                    .ToArray();

                // On case-sensitive filesystems it is possible to have two different
                // files whose paths differ only by case.  Because DIC matching is
                // deliberately case-insensitive, that situation is ambiguous and is
                // left unresolved rather than guessing.
                if (exact.Length == 1)
                {
                    FileInfo exactCandidate = exact[0];
                    FileInfo[] competingProjections = bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSizeForExactGuard)
                        ? sameSizeForExactGuard.Where(candidate =>
                            !GetPathComparer().Equals(Path.GetFullPath(candidate.FullName), Path.GetFullPath(exactCandidate.FullName)) &&
                            relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                            JolietPathProjectsToIsoPath(
                                relative,
                                expectedPath,
                                masteringNamingProfile,
                                terminalIsFile: true,
                                allowOpaqueTildeAlias: false))
                            .GroupBy(candidate => candidate.FullName, GetPathComparer())
                            .Select(group => group.First())
                            .ToArray()
                        : Array.Empty<FileInfo>();
                    bool competingProjection = competingProjections.Length > 0;

                    // CeQuadrat/WinOnCD can leave a literal numeric-looking filename and
                    // a generated _N alias mutually plausible. Age of Empires II contains
                    // four such 17-byte records whose payloads are all byte-identical. In
                    // that payload-neutral case the literal complete path is the strongest
                    // available pathname evidence, and retaining it prevents the weaker
                    // collision resolver from swapping Joliet names between extents.
                    // This payload-equivalence exception requires CeQuadrat/WinOnCD.
                    bool identicalCeQuadratAliasTie = competingProjection &&
                        IsCeQuadratOrWinOnCdNamingProfile(masteringNamingProfile) &&
                        competingProjections.All(candidate => SourcePayloadsAreIdentical(exactCandidate, candidate));

                    bool reciprocalLiteralIdentities = competingProjection &&
                        HasUniqueLiteralLevel1Identity(exactCandidate) &&
                        competingProjections.All(HasUniqueLiteralLevel1Identity);

                    // Defer a literal Joliet match if a same-size long name projects to the same primary identifier.
                    // Reciprocal exact Level-1 identities are distinct. The CeQuadrat exception requires equivalent
                    // payload placement.
                    if (!competingProjection || identicalCeQuadratAliasTie || reciprocalLiteralIdentities)
                    {
                        selected = exactCandidate;
                        break;
                    }
                }
            }

            // A collision can renumber an entire sibling sequence across file sizes. Require multiple independent
            // anchors between lexical source order and physical extent order, with exact sizes at every rank.
            if (selected is null && TryResolveLevel1CollisionFamilyByRank(entry, out FileInfo? rankedCollisionSource))
            {
                selected = rankedCollisionSource;
                matchMethod = "Joliet Level-1 collision directory: source lexical rank -> DIC extent rank + exact per-pair size";
            }

            // If the primary path is absent, project same-size Joliet paths to ISO9660 Level 1 and require a
            // unique match.
            if (selected is null && (entry.IsoFileFlags & 0x04) == 0 &&
                bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sizeCandidates))
            {
                string[] expectedAliases = GetDicEntryAliases(entry)
                    .Select(NormalizeDicRelativePath)
                    .ToArray();

                FileInfo[] FindProjectedCandidates(bool allowOpaqueTildeAlias) => sizeCandidates
                    .Where(candidate => SourceAvailableForEntry(candidate, entry))
                    .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                        expectedAliases.Any(expected => JolietPathProjectsToIsoPath(
                                            relative,
                                            expected,
                                            masteringNamingProfile,
                                            terminalIsFile: true,
                                            allowOpaqueTildeAlias: allowOpaqueTildeAlias)))
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(group => group.First())
                    .ToArray();

                // Opaque ~x tokens are allocator output, not a deterministic projection
                // of the display name. Let exact/ordinary projections establish their
                // candidate set first, and consult opaque aliases only when that set is
                // empty. Otherwise an unrelated same-sized ~x sibling can make a literal
                // or ordinary Joliet pathname appear ambiguous.
                FileInfo[] projected = FindProjectedCandidates(allowOpaqueTildeAlias: false);
                if (projected.Length == 0 &&
                    JolietNamingRuleService.ProfileExplicitlyAllows(masteringNamingProfile, "OpaqueTildeAlias"))
                {
                    projected = FindProjectedCandidates(allowOpaqueTildeAlias: true);
                }

                bool timestampDisambiguated = false;
                if (projected.Length > 1 && entry.RecordingTime is DateTimeOffset expectedRecordingTime)
                {
                    FileInfo[] timestampMatches = projected
                        .Where(candidate => SourceTimestampMatchesDicRecordingTime(candidate, expectedRecordingTime))
                        .ToArray();
                    if (timestampMatches.Length == 1)
                    {
                        projected = timestampMatches;
                        timestampDisambiguated = true;
                    }
                }

                if (projected.Length == 1)
                {
                    // Reject reverse ambiguity too: one Joliet source path must not be a
                    // plausible projection for another same-sized primary ISO record. If
                    // a ~N alias group was resolved by an exact source/DIC timestamp, apply
                    // the same timestamp constraint to the reverse check; the timestamp is
                    // evidence only after path+size compatibility has already been proven.
                    string relative = relativePaths[projected[0].FullName];
                    SkeletonContentEntry[] FindCompatibleEntries(bool allowOpaqueTildeAlias) => requiredEntries
                        .Where(other =>
                            (other.IsoFileFlags & 0x04) == 0 &&
                            other.DataLength == entry.DataLength &&
                            GetDicEntryAliases(other)
                                .Select(NormalizeDicRelativePath)
                                .Any(expected => JolietPathProjectsToIsoPath(
                                    relative,
                                    expected,
                                    masteringNamingProfile,
                                    terminalIsFile: true,
                                    allowOpaqueTildeAlias: allowOpaqueTildeAlias)) &&
                            (!timestampDisambiguated ||
                             (other.RecordingTime is DateTimeOffset otherRecordingTime &&
                              SourceTimestampMatchesDicRecordingTime(projected[0], otherRecordingTime))))
                        .ToArray();

                    SkeletonContentEntry[] compatibleEntries = FindCompatibleEntries(allowOpaqueTildeAlias: false);
                    if (compatibleEntries.Length == 0 &&
                        JolietNamingRuleService.ProfileExplicitlyAllows(masteringNamingProfile, "OpaqueTildeAlias"))
                    {
                        compatibleEntries = FindCompatibleEntries(allowOpaqueTildeAlias: true);
                    }

                    bool uniquelyMapsBackToCurrentEntry = compatibleEntries.Length == 1 &&
                        (ReferenceEquals(compatibleEntries[0], entry) ||
                         compatibleEntries[0].Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase));
                    if (uniquelyMapsBackToCurrentEntry)
                    {
                        selected = projected[0];
                        matchMethod = timestampDisambiguated
                            ? "Joliet path -> DIC primary ISO9660 record + exact size + unique recording timestamp"
                            : "Joliet path -> DIC primary ISO9660 record + exact size";
                    }
                }
            }

            if (selected is not null && SourceAvailableForEntry(selected, entry))
            {
                relativePaths.TryGetValue(selected.FullName, out string? sourceRelativePath);
                matches[entry.Path] = new SkeletonSourceMatch(
                    entry,
                    selected.FullName,
                    string.Empty,
                    false,
                    matchMethod,
                    sourceRelativePath);
                ClaimSource(selected, entry);
            }

            processedEntries++;
            if (TryClaimProgressSlot(ref lastProgressTick, 100))
            {
                progress?.Report(new SkeletonSourceScanProgress(
                    processedEntries,
                    requiredEntries.Length,
                    processedEntries,
                    requiredEntries.Length,
                    entry.Path));
            }
        }

        // Some mastering tools resolve ISO9660 Level-1 filename collisions by replacing the trailing
        // underscore of the projected 8-character stem with a numeric discriminator. The discriminator is
        // collision-order dependent, so never predict its number. Reconcile only the still-unmatched DIC
        // records against source files not already consumed by a stronger match, requiring complete
        // parent-path compatibility, collision-family compatibility, exact size, and bidirectional
        // uniqueness. Ordinary projections must remain in these candidate sets: excluding a source's own
        // literal identity can turn an ambiguous numeric family into a false swap.
        var usedSourcePaths = new HashSet<string>(
            matches.Values.Select(match => Path.GetFullPath(match.SourcePath)),
            GetPathComparer());
        SkeletonContentEntry[] collisionUnmatched = requiredEntries
            .Where(entry => !matches.ContainsKey(entry.Path))
            .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
            .ToArray();

        foreach (SkeletonContentEntry entry in collisionUnmatched)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize))
                continue;

            FileInfo[] candidates = sameSize
                .Where(candidate => SourceAvailableForEntry(candidate, entry))
                .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                    GetDicEntryAliases(entry)
                                        .Select(NormalizeDicRelativePath)
                                        .Any(expected => JolietPathMatchesIsoCollisionAlias(relative, expected) ||
                                            JolietPathProjectsToIsoPath(relative, expected, masteringNamingProfile,
                                                terminalIsFile: true, allowOpaqueTildeAlias: false)))
                .GroupBy(candidate => candidate.FullName, GetPathComparer())
                .Select(group => group.First())
                .ToArray();

            if (candidates.Length != 1)
                continue;

            FileInfo selected = candidates[0];
            string selectedRelative = relativePaths[selected.FullName];
            int reverseCompatibleEntries = requiredEntries.Count(other =>
                (other.IsoFileFlags & 0x04) == 0 &&
                other.DataLength == selected.Length &&
                GetDicEntryAliases(other)
                    .Select(NormalizeDicRelativePath)
                    .Any(expected => JolietPathMatchesIsoCollisionAlias(selectedRelative, expected) ||
                        JolietPathProjectsToIsoPath(selectedRelative, expected, masteringNamingProfile,
                            terminalIsFile: true, allowOpaqueTildeAlias: false)));

            if (reverseCompatibleEntries != 1)
                continue;

            matches[entry.Path] = new SkeletonSourceMatch(
                entry,
                selected.FullName,
                string.Empty,
                false,
                "Joliet collision alias -> DIC primary ISO9660 record + exact unique size",
                selectedRelative);
            ClaimSource(selected, entry);
        }

        // Final conservative timestamp fallback for still-unmatched ordinary files.
        // Some Joliet names cannot be projected back to their ISO9660 8.3 alias at all
        // (for example language-specific/manual filenames whose generated ~N alias is
        // unrelated to the long name).  In that case, stay inside the same proven
        // parent directory, require exact byte size, then allow the existing ISO9660
        // recording timestamp to identify one unique remaining source file.  Timestamp
        // evidence is never used globally or without parent+size compatibility, and the
        // reverse mapping must also be unique so two DIC records cannot claim one source.
        usedSourcePaths = new HashSet<string>(
            matches.Values.Select(match => Path.GetFullPath(match.SourcePath)),
            GetPathComparer());
        SkeletonContentEntry[] timestampUnmatched = requiredEntries
            .Where(entry => !matches.ContainsKey(entry.Path))
            .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
            .Where(entry => entry.RecordingTime is not null)
            .ToArray();

        foreach (SkeletonContentEntry entry in timestampUnmatched)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize) ||
                entry.RecordingTime is not DateTimeOffset expectedRecordingTime)
                continue;

            string[] expectedParents = GetDicEntryAliases(entry)
                .Select(NormalizeDicRelativePath)
                .Select(GetDicParentPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            FileInfo[] timestampFamilyCandidates = sameSize
                .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                    expectedParents.Any(expectedParent =>
                                        JolietParentProjectsToIsoParent(GetDicParentPath(relative), expectedParent)))
                .Where(candidate => SourceTimestampMatchesDicRecordingTime(candidate, expectedRecordingTime))
                .GroupBy(candidate => candidate.FullName, GetPathComparer())
                .Select(group => group.First())
                .ToArray();

            FileInfo[] candidates = timestampFamilyCandidates
                .Where(candidate => SourceAvailableForEntry(candidate, entry))
                .ToArray();

            if (candidates.Length != 1)
                continue;

            // Count the complete family before source consumption, including aliases
            // whose suffix is not decimal. A prior choice cannot prove a timestamp
            // singleton or start a cascade of mutually dependent identities.
            if (timestampFamilyCandidates.Length != 1)
                continue;

            FileInfo selected = candidates[0];
            string selectedRelative = relativePaths[selected.FullName];
            string selectedParent = GetDicParentPath(selectedRelative);

            int reverseCompatibleEntries = requiredEntries.Count(other =>
                (other.IsoFileFlags & 0x04) == 0 &&
                other.DataLength == selected.Length &&
                other.RecordingTime is DateTimeOffset otherRecordingTime &&
                GetDicEntryAliases(other)
                    .Select(NormalizeDicRelativePath)
                    .Select(GetDicParentPath)
                    .Any(expectedParent => JolietParentProjectsToIsoParent(selectedParent, expectedParent)) &&
                SourceTimestampMatchesDicRecordingTime(selected, otherRecordingTime));

            if (reverseCompatibleEntries != 1)
                continue;

            matches[entry.Path] = new SkeletonSourceMatch(
                entry,
                selected.FullName,
                string.Empty,
                false,
                "Same-directory exact size + unique DIC recording timestamp",
                selectedRelative);
            ClaimSource(selected, entry);
        }

        // Final formatter-evidence fallback for unresolved same-size siblings.
        //
        // Some mastering tools allocate file payloads in case-sensitive ordinal Joliet
        // filename order even when their primary ISO9660 aliases are unrelated (~N names
        // or formatter-generated hashes). Do not assume that ordering globally. First
        // require at least three already-matched ordinary siblings in the same projected
        // parent directory whose source filenames are strictly increasing in ordinal
        // order as their DIC extents increase. Only then may a remaining same-size
        // ambiguous set be paired by that proven extent/name order. Counts must match,
        // every candidate must stay in the same parent, and no source may already be used.
        usedSourcePaths = new HashSet<string>(
            matches.Values.Select(match => Path.GetFullPath(match.SourcePath)),
            GetPathComparer());

        SkeletonContentEntry[] ordinalUnmatched = requiredEntries
            .Where(entry => !matches.ContainsKey(entry.Path))
            .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
            .ToArray();

        var unmatchedByParentAndSize = ordinalUnmatched
            .GroupBy(entry =>
            {
                string parent = GetDicEntryAliases(entry)
                    .Select(NormalizeDicRelativePath)
                    .Select(GetDicParentPath)
                    .FirstOrDefault() ?? string.Empty;
                return (Parent: parent.ToUpperInvariant(), entry.DataLength);
            });

        foreach (var group in unmatchedByParentAndSize)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SkeletonContentEntry[] unresolved = group
                .OrderBy(entry => entry.ExtentLba)
                .ToArray();
            if (unresolved.Length < 2)
                continue;

            string expectedParent = GetDicEntryAliases(unresolved[0])
                .Select(NormalizeDicRelativePath)
                .Select(GetDicParentPath)
                .FirstOrDefault() ?? string.Empty;

            // Apply family ordering only when all unresolved aliases share a compatible prefix. Mixed families
            // still need parent-level ordering. Allow an unsuffixed first member and account for the shorter
            // prefix as ~9 becomes ~10.
            bool hasNumericAliasFamily = false;
            string numericFamilyParent = string.Empty;
            string numericFamilyPrefix = string.Empty;
            string numericFamilyExtension = string.Empty;
            foreach (SkeletonContentEntry candidateEntry in unresolved)
            {
                if (!TryGetNumericShortAliasFamilyParts(candidateEntry, out numericFamilyParent, out numericFamilyPrefix, out numericFamilyExtension))
                    continue;
                hasNumericAliasFamily = true;
                break;
            }

            if (hasNumericAliasFamily && unresolved.Any(entry =>
                    !EntryBelongsToNumericShortAliasFamily(entry, numericFamilyParent, numericFamilyPrefix, numericFamilyExtension)))
            {
                hasNumericAliasFamily = false;
            }

            FileInfo[] sourceCandidates = bySize.TryGetValue(unresolved[0].DataLength, out List<FileInfo>? sameSize)
                ? sameSize
                    .Where(candidate => !sourceClaims.ContainsKey(Path.GetFullPath(candidate.FullName)))
                    .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                        JolietParentProjectsToIsoParent(GetDicParentPath(relative), expectedParent))
                    // When the unresolved records belong to one proven ~N collision family,
                    // keep the ambiguity local to that family.  A common directory may contain
                    // unrelated files with the same tiny byte size; those must not prevent the
                    // already-proven sibling ordering rule from operating.
                    .Where(candidate => !hasNumericAliasFamily ||
                        (relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                         JolietSourceBelongsToNumericShortAliasFamily(
                             GetDicFilename(relative),
                             numericFamilyPrefix,
                             numericFamilyExtension)))
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(candidateGroup => candidateGroup.First())
                    .OrderBy(candidate => GetDicFilename(relativePaths[candidate.FullName]), StringComparer.Ordinal)
                    .ToArray()
                : Array.Empty<FileInfo>();

            if (sourceCandidates.Length != unresolved.Length)
                continue;

            var anchors = matches.Values
                .Where(match => (match.Entry.IsoFileFlags & 0x04) == 0)
                .Where(match => relativePaths.TryGetValue(match.SourcePath, out string? relative) &&
                                JolietParentProjectsToIsoParent(GetDicParentPath(relative), expectedParent))
                // Use only siblings from the same numeric alias family to infer ordering.
                .Where(match => !hasNumericAliasFamily ||
                                EntryBelongsToNumericShortAliasFamily(
                                    match.Entry,
                                    numericFamilyParent,
                                    numericFamilyPrefix,
                                    numericFamilyExtension,
                                    allowPlainFirstMember: false))
                .Select(match => new
                {
                    match.Entry.ExtentLba,
                    SourceName = relativePaths.TryGetValue(match.SourcePath, out string? relative)
                        ? GetDicFilename(relative)
                        : string.Empty
                })
                .Where(anchor => anchor.SourceName.Length > 0)
                .OrderBy(anchor => anchor.ExtentLba)
                .ToArray();

            if (anchors.Length < 3)
                continue;

            bool ordinalOrderProven = true;
            for (int i = 1; i < anchors.Length; i++)
            {
                if (StringComparer.Ordinal.Compare(anchors[i - 1].SourceName, anchors[i].SourceName) >= 0)
                {
                    ordinalOrderProven = false;
                    break;
                }
            }

            if (!ordinalOrderProven)
                continue;

            for (int i = 0; i < unresolved.Length; i++)
            {
                SkeletonContentEntry entry = unresolved[i];
                FileInfo selected = sourceCandidates[i];
                string selectedRelative = relativePaths[selected.FullName];

                matches[entry.Path] = new SkeletonSourceMatch(
                    entry,
                    selected.FullName,
                    string.Empty,
                    false,
                    "Same-directory exact size + DIC-proven ordinal Joliet extent order",
                    selectedRelative);
                ClaimSource(selected, entry);
            }
        }

        // A local extent/name interval can corroborate an intrinsic, reciprocal
        // parent/size singleton; it cannot disambiguate duplicate-size siblings.
        // Some ISO9660 generators use
        // one collision-number namespace across several long-name stems.  A record can
        // therefore jump from e.g. PREFIX~9 to PREF~105 even though the Joliet/source
        // names themselves remain locally ordered.  Do not try to infer that numbering
        // scheme.  Instead, when an unresolved entry is bracketed in physical extent
        // order by two already-proven source names in the same directory, accept a
        // a same-size source only if it is unique before any sources are consumed
        // and sorts strictly between independently identified neighbors.
        bool bracketProgress;
        do
        {
            bracketProgress = false;
            usedSourcePaths = new HashSet<string>(
                matches.Values.Select(match => Path.GetFullPath(match.SourcePath)),
                GetPathComparer());

            SkeletonContentEntry[] bracketUnmatched = requiredEntries
                .Where(entry => !matches.ContainsKey(entry.Path))
                .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
                .OrderBy(entry => entry.ExtentLba)
                .ToArray();

            foreach (SkeletonContentEntry entry in bracketUnmatched)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string entryParent = GetDicEntryAliases(entry)
                    .Select(NormalizeDicRelativePath)
                    .Select(GetDicParentPath)
                    .FirstOrDefault() ?? string.Empty;

                FileInfo[] candidates = bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize)
                    ? sameSize
                        .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                            JolietParentProjectsToIsoParent(GetDicParentPath(relative), entryParent))
                        .GroupBy(candidate => candidate.FullName, GetPathComparer())
                        .Select(g => g.First())
                        .ToArray()
                    : Array.Empty<FileInfo>();

                if (candidates.Length != 1 || !SourceAvailableForEntry(candidates[0], entry))
                    continue;

                if (requiredEntries.Where(other => (other.IsoFileFlags & 4) == 0 &&
                        other.DataLength == entry.DataLength && GetDicEntryAliases(other)
                            .Select(NormalizeDicRelativePath).Select(GetDicParentPath)
                            .Any(parent => JolietParentProjectsToIsoParent(GetDicParentPath(relativePaths[candidates[0].FullName]), parent)))
                    .Select(other => other.ExtentLba).Distinct().Count() != 1) continue;

                var localAnchors = matches.Values
                    .Where(IsIndependentDicBracketAnchor)
                    .Where(match => (match.Entry.IsoFileFlags & 0x04) == 0)
                    .Where(match => relativePaths.TryGetValue(match.SourcePath, out string? relative) &&
                                    JolietParentProjectsToIsoParent(GetDicParentPath(relative), entryParent))
                    .Select(match => new
                    {
                        match.Entry.ExtentLba,
                        SourceName = relativePaths.TryGetValue(match.SourcePath, out string? relative)
                            ? GetDicFilename(relative)
                            : string.Empty
                    })
                    .Where(anchor => anchor.SourceName.Length > 0)
                    .OrderBy(anchor => anchor.ExtentLba)
                    .ToArray();

                var before = localAnchors.LastOrDefault(anchor => anchor.ExtentLba < entry.ExtentLba);
                var after = localAnchors.FirstOrDefault(anchor => anchor.ExtentLba > entry.ExtentLba);
                if (before is null || after is null)
                    continue;

                // The two proven neighbors must themselves establish an increasing local
                // filename interval.  This deliberately avoids using a directory-wide
                // ordering assumption, which is not valid for every mastering program.
                if (StringComparer.Ordinal.Compare(before.SourceName, after.SourceName) >= 0)
                    continue;

                FileInfo[] bracketed = candidates
                    .Where(candidate =>
                    {
                        string name = GetDicFilename(relativePaths[candidate.FullName]);
                        return StringComparer.Ordinal.Compare(before.SourceName, name) < 0 &&
                               StringComparer.Ordinal.Compare(name, after.SourceName) < 0;
                    })
                    .ToArray();

                if (bracketed.Length != 1)
                    continue;

                // An unused literal spelling competes with an extent/name guess.
                // Keep both unresolved for whole-image verification rather than
                // allowing a speculative neighbor interval to claim that payload.
                if (candidates.Any(candidate => GetDicEntryAliases(entry).Any(alias =>
                    GetDicFilename(NormalizeDicRelativePath(alias)).Equals(candidate.Name, StringComparison.OrdinalIgnoreCase)) &&
                    !candidate.FullName.Equals(bracketed[0].FullName, StringComparison.OrdinalIgnoreCase)))
                    continue;

                FileInfo selected = bracketed[0];
                string selectedRelative = relativePaths[selected.FullName];
                matches[entry.Path] = new SkeletonSourceMatch(
                    entry,
                    selected.FullName,
                    string.Empty,
                    false,
                    "Same-directory exact size + DIC-proven local extent/name bracket",
                    selectedRelative);
                ClaimSource(selected, entry);
                bracketProgress = true;
            }
        }
        while (bracketProgress);

        // Propagate a short-name mapping across extensions only when two independent extensions agree on the
        // same long stem. Require the same parent, prefix and numeric suffix, exact size, matching extension
        // and one unused source.
        static bool TryGetNumericAliasIdentity(SkeletonContentEntry entry, out string parent, out string prefix, out int number, out string extension)
        {
            foreach (string alias in GetDicEntryAliases(entry))
            {
                string normalized = NormalizeDicRelativePath(alias);
                string file = GetDicFilename(normalized);
                int dot = file.LastIndexOf('.');
                string stem = dot > 0 ? file[..dot] : file;
                extension = dot > 0 ? file[(dot + 1)..].ToUpperInvariant() : string.Empty;
                Match m = Regex.Match(stem, @"^(?<prefix>[A-Z0-9_]{1,6})(?:~|_)(?<num>[1-9][0-9]*)$", RegexOptions.IgnoreCase);
                if (!m.Success || !int.TryParse(m.Groups["num"].Value, out number))
                    continue;

                parent = GetDicParentPath(normalized).ToUpperInvariant();
                prefix = m.Groups["prefix"].Value.ToUpperInvariant();
                return true;
            }

            parent = string.Empty;
            prefix = string.Empty;
            number = 0;
            extension = string.Empty;
            return false;
        }

        static string GetFilenameStem(string file)
        {
            int dot = file.LastIndexOf('.');
            return dot > 0 ? file[..dot] : file;
        }

        var numericIdentityAnchors = matches.Values
            .Select(match =>
            {
                if (!TryGetNumericAliasIdentity(match.Entry, out string parent, out string prefix, out int number, out string extension) ||
                    !relativePaths.TryGetValue(match.SourcePath, out string? relative))
                    return null;

                string sourceFile = GetDicFilename(relative);
                int sourceDot = sourceFile.LastIndexOf('.');
                string sourceExtension = sourceDot > 0 ? sourceFile[(sourceDot + 1)..].ToUpperInvariant() : string.Empty;
                if (!string.Equals(sourceExtension, extension, StringComparison.OrdinalIgnoreCase))
                    return null;

                return new
                {
                    Key = parent + "|" + prefix + "|" + number.ToString(CultureInfo.InvariantCulture),
                    Extension = extension,
                    LongStem = GetFilenameStem(sourceFile)
                };
            })
            .Where(anchor => anchor is not null)
            .Select(anchor => anchor!)
            .GroupBy(anchor => anchor.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                group.Key,
                DistinctExtensions = group.Select(x => x.Extension).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                LongStems = group.Select(x => x.LongStem).Distinct(StringComparer.Ordinal).ToArray()
            })
            .Where(group => group.DistinctExtensions >= 2 && group.LongStems.Length == 1)
            .ToDictionary(group => group.Key, group => group.LongStems[0], StringComparer.OrdinalIgnoreCase);

        foreach (SkeletonContentEntry entry in requiredEntries.Where(entry => !matches.ContainsKey(entry.Path)).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryGetNumericAliasIdentity(entry, out string parent, out string prefix, out int number, out string extension))
                continue;

            string key = parent + "|" + prefix + "|" + number.ToString(CultureInfo.InvariantCulture);
            if (!numericIdentityAnchors.TryGetValue(key, out string? provenLongStem))
                continue;

            FileInfo[] candidates = bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize)
                ? sameSize
                    .Where(candidate => SourceAvailableForEntry(candidate, entry))
                    .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                        JolietParentProjectsToIsoParent(GetDicParentPath(relative), parent))
                    .Where(candidate =>
                    {
                        string sourceFile = GetDicFilename(relativePaths[candidate.FullName]);
                        int dot = sourceFile.LastIndexOf('.');
                        string sourceExtension = dot > 0 ? sourceFile[(dot + 1)..] : string.Empty;
                        return string.Equals(sourceExtension, extension, StringComparison.OrdinalIgnoreCase) &&
                               string.Equals(GetFilenameStem(sourceFile), provenLongStem, StringComparison.Ordinal);
                    })
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(group => group.First())
                    .ToArray()
                : Array.Empty<FileInfo>();

            if (candidates.Length != 1)
                continue;

            FileInfo selected = candidates[0];
            string selectedRelative = relativePaths[selected.FullName];
            matches[entry.Path] = new SkeletonSourceMatch(
                entry,
                selected.FullName,
                string.Empty,
                false,
                "Same-directory exact size + proven numeric alias identity across sibling extensions",
                selectedRelative);
            ClaimSource(selected, entry);
        }

        // Ordinal source order remains a candidate until complete image hashes verify.
        // DicClosedOrdinalFamilyRecoveryService tests complete reciprocal families.

        // Repeat family matching until no assignments change. A new match may provide the second anchor for
        // another sibling.
        bool simulatorRuleProgress;
        do
        {
            simulatorRuleProgress = false;

            // Windows NT hashed 8.3 names (RtlGenerate8dot3Name checksum form) are deterministic
            // from the long filename. Require exact length, compatible parent, recording timestamp
            // where DIC has one, one unused candidate, and the exact checksum-form alias.
            foreach (SkeletonContentEntry entry in requiredEntries
                         .Where(entry => !matches.ContainsKey(entry.Path))
                         .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
                         .ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string[] targetAliases = GetDicEntryAliases(entry)
                    .Select(NormalizeDicRelativePath)
                    .ToArray();
                string[] hashedTargetLeaves = targetAliases
                    .Select(GetDicFilename)
                    .Select(StripIsoVersionForMatching)
                    .Where(leaf => Regex.IsMatch(leaf, @"^[A-Z0-9_]{2}[0-9A-F]{4}~1(?:\.[A-Z0-9_]{1,3})?$", RegexOptions.IgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (hashedTargetLeaves.Length == 0 || !bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize))
                    continue;

                string[] targetParents = targetAliases.Select(GetDicParentPath)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                FileInfo[] candidates = sameSize
                    .Where(candidate => SourceAvailableForEntry(candidate, entry))
                    .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                        targetParents.Any(parent => JolietParentProjectsToIsoParent(GetDicParentPath(relative), parent)))
                    .Where(candidate => entry.RecordingTime is not DateTimeOffset timestamp ||
                                        SourceTimestampMatchesDicRecordingTime(candidate, timestamp))
                    .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                        hashedTargetLeaves.Any(target => WindowsHashed83Leaf(GetDicFilename(relative))
                                            .Equals(target, StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(group => group.First())
                    .ToArray();

                if (candidates.Length != 1)
                    continue;

                FileInfo selected = candidates[0];
                string selectedRelative = relativePaths[selected.FullName];
                matches[entry.Path] = new SkeletonSourceMatch(entry, selected.FullName, string.Empty, false,
                    "DICSimulator WINDOWS_NT_HASHED_83_EXACT", selectedRelative);
                ClaimSource(selected, entry);
                simulatorRuleProgress = true;
            }

            // Deterministic Windows hashed-8.3 path-chain resolver. The existing WINDOWS_NT_HASHED_83_EXACT rule
            // requires a previously-proven parent map; that is too restrictive when parent directories themselves
            // were generated with Windows checksum aliases. Here every path component is compared
            // deterministically: an ordinary ISO9660 projection or the exact RtlGenerate8dot3Name checksum-form
            // alias may satisfy the corresponding target component. Exact size/time and one unused source remain
            // mandatory, so this does not turn into a fuzzy path guess.
            foreach (SkeletonContentEntry entry in requiredEntries
                         .Where(entry => !matches.ContainsKey(entry.Path))
                         .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
                         .ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string[] targetAliases = GetDicEntryAliases(entry)
                    .Select(NormalizeDicRelativePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (!bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize))
                    continue;

                FileInfo[] candidates = sameSize
                    .Where(candidate => SourceAvailableForEntry(candidate, entry))
                    .Where(candidate => entry.RecordingTime is not DateTimeOffset timestamp ||
                                        SourceTimestampMatchesDicRecordingTime(candidate, timestamp))
                    .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                        targetAliases.Any(target => WindowsHashed83PathProjectsToTarget(relative, target)))
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(group => group.First())
                    .ToArray();

                if (candidates.Length != 1)
                    continue;

                FileInfo selected = candidates[0];
                matches[entry.Path] = new SkeletonSourceMatch(entry, selected.FullName, string.Empty, false,
                    "DICSimulator WINDOWS_NT_HASHED_83_PATH_CHAIN_EXACT", relativePaths[selected.FullName]);
                ClaimSource(selected, entry);
                simulatorRuleProgress = true;
            }

            // Each directory or leaf may use an ordinary ISO projection or a three-character folded prefix plus
            // the hexadecimal one-based ordinal among all siblings. Require exact size, timestamp and uniqueness.
            foreach (SkeletonContentEntry entry in requiredEntries
                         .Where(entry => !matches.ContainsKey(entry.Path))
                         .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
                         .ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize))
                    continue;
                string[] targetAliases = GetDicEntryAliases(entry)
                    .Select(NormalizeDicRelativePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                FileInfo[] candidates = sameSize
                    .Where(candidate => SourceAvailableForEntry(candidate, entry))
                    .Where(candidate => entry.RecordingTime is not DateTimeOffset timestamp ||
                                        SourceTimestampMatchesDicRecordingTime(candidate, timestamp))
                    .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                        targetAliases.Any(target => Prefix3HexOrdinalPathProjectsToTarget(directory, relative, target,
                                            primoLiteralPrefix: ordinalPolicy.LiteralSpacePrefix, allowShortPrefix: ordinalPolicy.AllowShortPrefix)))
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(group => group.First())
                    .ToArray();

                if (candidates.Length != 1)
                    continue;

                FileInfo selected = candidates[0];
                matches[entry.Path] = new SkeletonSourceMatch(entry, selected.FullName, string.Empty, false,
                    ordinalMatchMethod, relativePaths[selected.FullName]);
                ClaimSource(selected, entry);
                simulatorRuleProgress = true;
            }

            // Learned ordinal/lexical ranks do not independently prove identity.
            // Do not let provisional family claims seed later parent mappings.

            // Once stronger mappings have proved that this disc actually uses the Windows NT checksum-form 8.3
            // namespace, an exact RtlGenerate8dot3Name leaf is strong enough to cross an unresolved parent alias.
            // This is deliberately a disc-profile rule: without an earlier proven hashed-8.3 mapping it does not
            // run. Exact size, compatible DIC timestamp, source availability and one surviving candidate are
            // still mandatory.
            bool provenWindows83Profile = matches.Values.Any(match =>
                match.MatchMethod.Equals("DICSimulator WINDOWS_NT_HASHED_83_EXACT", StringComparison.OrdinalIgnoreCase) ||
                match.MatchMethod.Equals("DICSimulator WINDOWS_NT_HASHED_83_PATH_CHAIN_EXACT", StringComparison.OrdinalIgnoreCase) ||
                match.MatchMethod.Equals("DICSimulator WINDOWS_NT_HASHED_83_FROM_PROVEN_DISC_PROFILE", StringComparison.OrdinalIgnoreCase));

            if (provenWindows83Profile)
            {
                foreach (SkeletonContentEntry entry in requiredEntries
                             .Where(entry => !matches.ContainsKey(entry.Path))
                             .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
                             .ToArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize))
                        continue;

                    string[] hashedLeaves = GetDicEntryAliases(entry)
                        .Select(NormalizeDicRelativePath)
                        .Select(GetDicFilename)
                        .Select(StripIsoVersionForMatching)
                        .Where(leaf => Regex.IsMatch(leaf, @"^[A-Z0-9_]{2}[0-9A-F]{4}~1(?:\.[A-Z0-9_]{1,3})?$", RegexOptions.IgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    if (hashedLeaves.Length == 0)
                        continue;

                    FileInfo[] candidates = sameSize
                        .Where(candidate => SourceAvailableForEntry(candidate, entry))
                        .Where(candidate => entry.RecordingTime is not DateTimeOffset timestamp ||
                                            SourceTimestampMatchesDicRecordingTime(candidate, timestamp))
                        .Where(candidate => relativePaths.TryGetValue(candidate.FullName, out string? relative) &&
                                            hashedLeaves.Any(target => WindowsHashed83Leaf(GetDicFilename(relative))
                                                .Equals(target, StringComparison.OrdinalIgnoreCase)))
                        .GroupBy(candidate => candidate.FullName, GetPathComparer())
                        .Select(group => group.First())
                        .ToArray();
                    if (candidates.Length != 1)
                        continue;

                    FileInfo selected = candidates[0];
                    matches[entry.Path] = new SkeletonSourceMatch(entry, selected.FullName, string.Empty, false,
                        "DICSimulator WINDOWS_NT_HASHED_83_FROM_PROVEN_DISC_PROFILE", relativePaths[selected.FullName]);
                    ClaimSource(selected, entry);
                    simulatorRuleProgress = true;
                }
            }

            // A proved child mapping also proves its parent-directory correspondence. Rebuild that parent map
            // after every progress pass and retry unresolved children inside mutual-unique parent pairs. This is
            // the important fixpoint behaviour: a newly proven folder can immediately unlock siblings that were
            // previously blocked by an opaque ISO9660 directory alias.
            Dictionary<string, string> provenParents = BuildProvenParentMap();
            foreach (var literalMatch in MatchProvenParentLiteralFiles(inspection, matches, files,
                         relativePaths, provenParents, masteringNamingProfile, cancellationToken))
            {
                ClaimSource(new FileInfo(literalMatch.SourcePath), literalMatch.Entry);
                simulatorRuleProgress = true;
            }
            foreach (var timestampMatch in MatchProvenParentTimestampFiles(inspection, matches, files,
                         relativePaths, provenParents, cancellationToken))
            {
                ClaimSource(new FileInfo(timestampMatch.SourcePath), timestampMatch.Entry);
                simulatorRuleProgress = true;
            }

            // Require mutual uniqueness by size and timestamp across the full source and target sets before
            // removing claimed entries.
            SkeletonContentEntry[] residualTargets = requiredEntries
                .Where(entry => !matches.ContainsKey(entry.Path))
                .Where(entry => (entry.IsoFileFlags & 0x04) == 0)
                .Where(entry => entry.RecordingTime is not null)
                .ToArray();
            foreach (SkeletonContentEntry entry in residualTargets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!bySize.TryGetValue(entry.DataLength, out List<FileInfo>? sameSize) ||
                    entry.RecordingTime is not DateTimeOffset expectedTime)
                    continue;

                FileInfo[] candidates = sameSize
                    .Where(candidate => SourceTimestampMatchesDicRecordingTime(candidate, expectedTime))
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(group => group.First())
                    .ToArray();
                if (candidates.Length != 1 || !SourceAvailableForEntry(candidates[0], entry))
                    continue;

                FileInfo selected = candidates[0];
                int reverseCompatibleTargets = requiredEntries.Count(other =>
                    (other.IsoFileFlags & 4) == 0 &&
                    other.DataLength == selected.Length &&
                    other.RecordingTime is DateTimeOffset otherTime &&
                    SourceTimestampMatchesDicRecordingTime(selected, otherTime));
                if (reverseCompatibleTargets != 1)
                    continue;

                matches[entry.Path] = new SkeletonSourceMatch(entry, selected.FullName, string.Empty, false,
                    "DICSimulator RESIDUAL_MUTUAL_UNIQUE_SIZE_TIMESTAMP", relativePaths[selected.FullName]);
                ClaimSource(selected, entry);
                simulatorRuleProgress = true;
            }
        }
        while (simulatorRuleProgress);

        // Zero-length ordinary files require no payload, so they are intentionally
        // absent from requiredEntries.  They may still physically exist in an extracted
        // source tree, however, and that pathname is useful evidence when reconstructing
        // Joliet.  Record a unique exact path+size match without hashing/copying data.
        // This match is identity-only and must never become a queued payload.
        SkeletonContentEntry[] zeroLengthEntries = inspection.Entries
            .Where(e => e.CanRestore && e.IsEmpty && e.DataLength == 0)
            .Where(e => e.SpecialKind == SkeletonSpecialKind.None)
            .Where(e => (e.IsoFileFlags & 0x04) == 0)
            .ToArray();

        foreach (SkeletonContentEntry entry in zeroLengthEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileInfo? selected = null;

            foreach (string alias in GetDicEntryAliases(entry))
            {
                string expectedPath = NormalizeDicRelativePath(alias);
                string expectedName = GetDicFilename(expectedPath);
                string key = DicPathSizeKey(expectedPath, 0);
                if (!bySizeAndPath.TryGetValue(key, out List<FileInfo>? candidates))
                    continue;

                FileInfo[] exact = candidates
                    .Where(candidate => candidate.Length == 0)
                    .Where(candidate => candidate.Name.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(candidate => candidate.FullName, GetPathComparer())
                    .Select(group => group.First())
                    .ToArray();

                if (exact.Length == 1)
                {
                    selected = exact[0];
                    break;
                }
            }

            if (selected is not null)
            {
                relativePaths.TryGetValue(selected.FullName, out string? sourceRelativePath);
                matches[entry.Path] = new SkeletonSourceMatch(
                    entry,
                    selected.FullName,
                    string.Empty,
                    false,
                    "Joliet/ISO9660 exact zero-length source path (no payload required)",
                    sourceRelativePath);
            }
        }

        // If at least one entry required the Joliet->ISO projection fallback, the
        // selected folder is demonstrably a Joliet/user-visible tree. Exact primary-
        // compatible names from the same scan are therefore also valid Joliet name
        // evidence (many files have identical names in both namespaces).
        bool scanIsJolietTree = matches.Values.Any(match =>
            match.MatchMethod.StartsWith("Joliet ", StringComparison.OrdinalIgnoreCase));
        if (scanIsJolietTree)
        {
            foreach (string key in matches.Keys.ToArray())
            {
                SkeletonSourceMatch match = matches[key];
                if (!string.IsNullOrWhiteSpace(match.SourceRelativePath) &&
                    match.MatchMethod.Equals("ISO9660 exact relative path+filename+size", StringComparison.OrdinalIgnoreCase))
                {
                    matches[key] = match with
                    {
                        MatchMethod = "Joliet tree path (primary-compatible spelling) + exact size"
                    };
                }
            }
        }

        // A mounted optical disc may expose only its primary ISO9660 namespace through
        // normal filesystem enumeration even though the disc also contains Joliet. Read
        // the supplementary tree directly from the read-only volume and attach only
        // one-to-one extent/length mappings to source matches already proven above.
        // This changes pathname evidence only; payload identity and placement remain
        // governed by the existing DIC matching rules.
        IReadOnlyDictionary<string, string> mountedDiscJolietPaths =
            MountedDiscJolietPathService.TryRead(directory, cancellationToken);
        MountedDiscJolietPathService.EnrichMatches(matches, mountedDiscJolietPaths);

        MatchCompactedCollisionFamilies(inspection, matches, files, relativePaths, cancellationToken);
        MatchCompleteTruncatedLiteralParents(inspection, matches, files, relativePaths, BuildProvenParentMap());
        MatchClosedLiteralAliasPairs(inspection, matches, files, relativePaths, BuildProvenParentMap());
        MatchProvenNumericAliasRanks(inspection, matches, files, relativePaths, BuildProvenParentMap(), cancellationToken);
        MatchEquivalentDicPayloads(inspection, matches, files, relativePaths, BuildProvenParentMap(), cancellationToken);
        MatchCompleteOpaqueAliasParents(inspection, matches, files, relativePaths, cancellationToken);

        // Earlier payload projection may already have matched a hexadecimal
        // ordinal alias by unique size. Revalidate its full path against the real
        // sibling counter before treating the long name as Joliet identity evidence.
        foreach (string key in matches.Keys.ToArray())
        {
            SkeletonSourceMatch match = matches[key];
            if (match.Entry.SpecialKind != SkeletonSpecialKind.None || string.IsNullOrWhiteSpace(match.SourceRelativePath) ||
                DicLogImportService.MatchMethodProvesJolietIdentity(match.MatchMethod)) continue;
            string[] aliases = GetDicEntryAliases(match.Entry).Select(NormalizeDicRelativePath).ToArray();
            if (!aliases.Any(alias => alias.Split('/').Any(component => Regex.IsMatch(component,
                    @"^[A-Z0-9_]{0,3}_[0-9A-F]{4}(?:\.[^.]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))) continue;
            if (new FileInfo(match.SourcePath).Length == match.Entry.DataLength &&
                aliases.Any(alias => Prefix3HexOrdinalPathProjectsToTarget(directory, match.SourceRelativePath, alias,
                    primoLiteralPrefix: ordinalPolicy.LiteralSpacePrefix, allowShortPrefix: ordinalPolicy.AllowShortPrefix)))
                matches[key] = match with { MatchMethod = ordinalMatchMethod };
        }

        // Zero-byte files have no payload to hash, but a proven parent and unique
        // residual zero-byte identity can supply a Joliet name, including a hashed
        // primary alias. Keep it as an identity-only match so spelling retries can
        // revisit suffixes removed by Windows without queueing any payload.
        var zeroSources = files.Where(file => file.Length == 0 && relativePaths.ContainsKey(file.FullName)).ToArray();
        var zeroPaths = zeroSources.Select(file => "/" + NormalizeDicRelativePath(relativePaths[file.FullName])).ToArray();
        foreach (var entry in zeroLengthEntries.Where(entry => !matches.ContainsKey(entry.Path)))
        {
            string? path = DicLogImportService.TryResolveZeroLengthJolietPath(entry.IsoOriginalPath ?? entry.Path,
                inspection.Entries, matches, zeroPaths);
            if (path is null) continue;
            FileInfo? file = zeroSources.SingleOrDefault(file =>
                ("/" + NormalizeDicRelativePath(relativePaths[file.FullName])).Equals(path, StringComparison.Ordinal));
            if (file is not null)
                matches[entry.Path] = new(entry, file.FullName, string.Empty, false,
                    "Same-directory unique zero-byte source identity + proven Joliet parent", relativePaths[file.FullName]);
        }

        progress?.Report(new SkeletonSourceScanProgress(
            requiredEntries.Length,
            requiredEntries.Length,
            requiredEntries.Length,
            requiredEntries.Length,
            string.Empty));

        RecheckWeakEquivalentDicIdentities(matches, files, relativePaths, cancellationToken);
        RevalidateWindowsHashedDicIdentities(inspection, matches, files, relativePaths, directory, cancellationToken);
        MatchDicCoveredAllocationPayloads(inspection, matches, directory, cancellationToken);
        return matches;
    }

    internal static bool DicSourceFilesHaveIdenticalPayloads(
        string firstPath,
        string secondPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var first = new FileStream(
                firstPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                128 * 1024,
                FileOptions.SequentialScan);
            using var second = new FileStream(
                secondPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                128 * 1024,
                FileOptions.SequentialScan);
            if (first.Length != second.Length)
                return false;

            byte[] firstBuffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            byte[] secondBuffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                long remaining = first.Length;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(firstBuffer.Length, remaining);
                    first.ReadExactly(firstBuffer.AsSpan(0, count));
                    second.ReadExactly(secondBuffer.AsSpan(0, count));
                    if (!firstBuffer.AsSpan(0, count).SequenceEqual(secondBuffer.AsSpan(0, count)))
                        return false;
                    remaining -= count;
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(firstBuffer);
                ArrayPool<byte>.Shared.Return(secondBuffer);
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsCeQuadratOrWinOnCdNamingProfile(JolietNamingProfile? profile)
    {
        if (profile is null)
            return false;

        static bool HasFormatterName(string value)
            => value.Contains("CEQUADRAT", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("CEQUDRAT", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("WINONCD", StringComparison.OrdinalIgnoreCase);

        return HasFormatterName(profile.Name) ||
               HasFormatterName(profile.ApplicationContains) ||
               HasFormatterName(profile.DataPreparerContains) ||
               HasFormatterName(profile.IdentityContains);
    }

    private static void AddCandidate(Dictionary<string, List<FileInfo>> dictionary, string key, FileInfo file)
    {
        if (!dictionary.TryGetValue(key, out List<FileInfo>? values))
            dictionary[key] = values = new List<FileInfo>();
        values.Add(file);
    }

    private static bool TryClaimProgressSlot(ref long lastTick, int minimumIntervalMilliseconds)
    {
        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref lastTick);
        if (now - previous < minimumIntervalMilliseconds)
            return false;

        return Interlocked.CompareExchange(ref lastTick, now, previous) == previous;
    }

    private static bool PathsEqual(string left, string right)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
    }
}
