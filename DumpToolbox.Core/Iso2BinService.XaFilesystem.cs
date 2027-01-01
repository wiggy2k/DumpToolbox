using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    private sealed record XaSubmodeProfile(string Name, byte[] Submodes, int VolumeSectors = 0,
        int[]? FileEnds = null, int[]? RecordEnds = null, int[]? ExtentBoundaries = null,
        XaDirectory[]? MarkerDirectories = null, int BridgeTail = 0);

    private sealed class XaDirectory(int start, int count, bool primary, bool lastSectorHasData, int occupiedCount)
    {
        public int Start { get; } = start;
        public int Count { get; } = count;
        public bool Primary { get; } = primary;
        public bool LastSectorHasData { get; } = lastSectorHasData;
        public int OccupiedCount { get; } = occupiedCount;
        public List<(int Start, int Bytes)> Files { get; } = [];
        public List<XaDirectory> Children { get; } = [];
        public string? Signature { get; set; }
        public int LastRecordEnd { get; set; }
        public int LastRecordLength { get; set; }
    }

    // Accept Easy CD Creator subheader profiles only after all supplied image hashes match.
    private static async Task<IEnumerable<XaSubmodeProfile>> ReadXaFilesystemProfilesAsync(
        string path, int sectors, IProgress<string>? activity, CancellationToken ct, bool extended = false, bool targeted = false)
    {
        if (sectors < 17) return [];
        try
        {
            await using var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.RandomAccess, 64 * 1024);
            var descriptors = new List<(int Lba, byte[] Data)>();
            string application = "";
            for (int lba = 16; lba < Math.Min(sectors, 64); lba++)
            {
                byte[] data = await Payload(lba, CookedSectorSize);
                if (!data.AsSpan(1, 5).SequenceEqual(Cd001)) break;
                descriptors.Add((lba, data));
                if (data[0] == 1) application = Encoding.ASCII.GetString(data, 574, 128).Trim('\0', ' ');
                if (data[0] == 255) break;
            }
            if (!descriptors.Any(d => d.Data[0] == 1)) return [];
            int addressBias = await InferXaAddressBiasAsync(path, sectors, ct);
            int Physical(int location) => location == 0 ? 0 : checked(location - addressBias);
            int volumeSectors = Le32(descriptors.First(d => d.Data[0] == 1).Data, 80);
            bool bridge = targeted && addressBias == 0 && volumeSectors > sectors &&
                descriptors.First(d => d.Data[0] == 1).Data.AsSpan(8, 32).StartsWith("CD-RTOS CD-BRIDGE"u8);
            bool externalFiles = false;
            byte[] systemPayload = await Payload(0, 16 * CookedSectorSize);
            bool blankSystemArea = systemPayload.AsSpan().IndexOfAnyExcept((byte)0) < 0;
            var hfsRanges = await ReadHfsRanges();

            var directories = new Dictionary<int, XaDirectory>();
            var roots = new List<XaDirectory>();
            var files = new HashSet<(int Start, int Count)>();
            var tables = new HashSet<(int Start, int Count)>();
            foreach (var (_, data) in descriptors)
            {
                if (data[0] is not (1 or 2)) continue;
                int tableCount = SectorCount(Le32(data, 132));
                foreach (int location in new[] { Le32(data, 140), Le32(data, 144), Be32(data, 148), Be32(data, 152) })
                {
                    if (location == 0) continue;
                    CheckRange(Physical(location), tableCount);
                    tables.Add((Physical(location), tableCount));
                }
                roots.Add(await ReadDirectory(Physical(Le32(data, 158)), Le32(data, 166), data[0] == 1, 0));
            }
            if (directories.Count == 0) return [];

            // Match namespaces by physical file extents and directory-tree shape,
            // not by names: primary 8.3 aliases need not sort like Joliet names.
            var primarySizes = directories.Values.Where(d => d.Primary)
                .GroupBy(d => Signature(d, new HashSet<int>()))
                .ToDictionary(g => g.Key, g => g.Select(d => d.Count).Distinct().ToArray());
            foreach (var directory in directories.Values) Signature(directory, new HashSet<int>());
            var partialFiles = directories.Values.SelectMany(d => d.Files).Where(f => f.Bytes > 0)
                .GroupBy(f => (f.Start, Count: SectorCount(f.Bytes)))
                .Where(g => g.All(f => f.Bytes % CookedSectorSize != 0)).Select(g => g.Key).ToHashSet();
            var fileLengths = directories.Values.SelectMany(d => d.Files).Where(f => f.Bytes > 0)
                .GroupBy(f => (f.Start, Count: SectorCount(f.Bytes)))
                .ToDictionary(g => g.Key, g => g.Select(f => f.Bytes).Distinct().ToArray());
            var metadataGaps = await ReadBlankMetadataGaps();
            int[] emptyFileSectors = files.Where(f => f.Count == 0 && f.Start >= 16 && f.Start < sectors)
                .Select(f => f.Start).Distinct()
                .Where(lba => !files.Any(f => f.Count > 0 && lba >= f.Start && lba - f.Start < f.Count) &&
                    !directories.Values.Any(d => lba >= d.Start && lba - d.Start < d.Count) &&
                    !tables.Any(t => lba >= t.Start && lba - t.Start < t.Count) &&
                    !descriptors.Any(d => d.Lba == lba)).ToArray();
            int[] fileEnds = files.Where(f => f.Count > 0).Select(f => f.Start + f.Count - 1).Distinct().Order().ToArray();
            int[] recordEnds = descriptors.Select(d => d.Lba)
                .Concat(tables.Where(t => t.Count > 0).Select(t => t.Start + t.Count - 1))
                .Concat(directories.Values.Where(d => d.Count > 0).Select(d => d.Start + d.Count - 1))
                .Except(fileEnds).Distinct().Order().ToArray();
            byte[] Legacy() => Build(false, descriptors, tables, files, directories, primarySizes);
            byte[] Roxio() => Build(true, descriptors, tables, files, directories, primarySizes);
            int[] boundaries = files.SelectMany(f => new[] { f.Start, f.Start + f.Count })
                .Concat(directories.Values.SelectMany(d => new[] { d.Start, d.Start + d.Count }))
                .Concat(tables.SelectMany(t => new[] { t.Start, t.Start + t.Count }))
                .Concat(descriptors.SelectMany(d => new[] { d.Lba, d.Lba + 1 })).Distinct().Order().ToArray();
            if (externalFiles)
            {
                int end = boundaries[^1];
                if (descriptors[^1].Data[0] != 255 || end + 10 >= sectors) return [];
                byte[] map = Legacy();
                map[descriptors[^1].Lba] = 0x89;
                foreach (var d in directories.Values)
                    if (d.Count > 0) map[d.Start + d.Count - 1] = 0x89;
                return [new("CD-Bridge external files", map, BridgeTail: sectors - end - 10)];
            }

            XaDirectory[]? markerDirectories = null;
            byte[]? trailer = null;
            if (targeted && sectors - volumeSectors is 150 or 152 && boundaries[^1] <= volumeSectors &&
                application.Contains("EASY CD CREATOR 4", StringComparison.OrdinalIgnoreCase))
            {
                trailer = await Payload(volumeSectors, (sectors - volumeSectors) * CookedSectorSize);
                if (trailer.AsSpan(0, 150 * CookedSectorSize).IndexOfAnyExcept((byte)0) < 0)
                    markerDirectories = directories.Values.ToArray();
            }
            return Profiles().Select(p => p with { ExtentBoundaries = boundaries });

            IEnumerable<XaSubmodeProfile> Profiles()
            {
                // Build one map at a time: a large disc must not retain thousands
                // of sector maps. IDs order hypotheses; they never exclude them.
                var seen = new HashSet<string>();
                bool Unique(byte[] map) => seen.Add(Convert.ToHexString(SHA256.HashData(map)));
                int originalMaps = 0;
                bool addedGenericMaps = false;
                if (application.Contains("PRIMO", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] primo = Flexible(8, 8, 0x89, 4, 2, 9);
                    if (volumeSectors > 0 && volumeSectors < sectors)
                        Array.Clear(primo, volumeSectors + 1, sectors - volumeSectors - 1);
                    if (Unique(primo)) { originalMaps++; yield return new("PrimoSDK (08 system, 09 metadata, 89 file ends, 08/00 post-volume)", primo, volumeSectors, fileEnds, recordEnds); }
                }
                foreach (bool roxio in application.Contains("CREATOR 5", StringComparison.OrdinalIgnoreCase) ? new[] { true, false } : new[] { false, true })
                {
                    byte[] map = roxio ? Roxio() : Legacy();
                    if (!roxio && markerDirectories is not null)
                    {
                        var markers = (byte[])map.Clone();
                        for (int i = volumeSectors + 150; i < sectors; i++)
                            if (trailer!.AsSpan((i - volumeSectors) * CookedSectorSize, CookedSectorSize).IndexOfAnyExcept((byte)0) >= 0)
                                markers[i] = 8;
                        yield return new("Easy CD Creator 4 directory markers", markers, MarkerDirectories: markerDirectories);
                    }
                    if (Unique(map)) { originalMaps++; yield return new(roxio ? "Easy CD Creator 5 (primary-sized Joliet markers)" : "Easy CD Creator 4 (file/directory end markers)", map, volumeSectors, fileEnds, recordEnds); }
                }
                // Preserve the original first three extended maps: the bounded
                // independent-flags stage intentionally uses precisely those maps.
                if (!extended || originalMaps >= 3)
                {
                    foreach (var extra in GenericMaps()) if (Unique(extra.Submodes)) yield return extra;
                    addedGenericMaps = true;
                }
                if (!extended) yield break;
                foreach (byte background in new byte[] { 0, 8 })
                foreach (byte system in new byte[] { 0, 8 })
                foreach (byte fileEnd in new byte[] { 0x89, 0x88, 8, 9 })
                for (int directory = 0; directory < 10; directory++)
                for (int table = 0; table < 5; table++)
                foreach (byte descriptor in new byte[] { 9, 8, 0x89 })
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] map = Flexible(background, system, fileEnd, directory, table, descriptor);
                    string name = $"Roxio/Primo variation: gaps {background:X2}, system {system:X2}, file ends {fileEnd:X2}, directory policy {directory}, tablePolicy {table}, descriptors {descriptor:X2}";
                    if (Unique(map)) { originalMaps++; yield return new(name, map, volumeSectors, fileEnds, recordEnds); }
                    if (!addedGenericMaps && originalMaps >= 3)
                    {
                        foreach (var extra in GenericMaps()) if (Unique(extra.Submodes)) yield return extra;
                        addedGenericMaps = true;
                    }
                    if (addedGenericMaps)
                    {
                        byte[] terminal = TerminatorEof(map);
                        if (Unique(terminal)) yield return new(name + "; descriptor terminator EOF", terminal, volumeSectors, fileEnds, recordEnds);
                    }
                }

                IEnumerable<XaSubmodeProfile> GenericMaps()
                {
                    foreach (var profile in GenericBaseMaps())
                    foreach (bool padding in metadataGaps.Count > 0 ? new[] { false, true } : new[] { false })
                    {
                        XaSubmodeProfile padded = profile;
                        if (padding)
                        {
                            byte[] gapMarked = (byte[])profile.Submodes.Clone();
                            foreach (var gap in metadataGaps) Array.Fill(gapMarked, (byte)0x89, gap.Start, gap.Count);
                            padded = profile with { Name = profile.Name + "; blank metadata allocation gaps 89", Submodes = gapMarked };
                        }
                        foreach (var reserved in Reservations(padded))
                        {
                            yield return reserved;
                            if (hfsRanges.Count == 0) continue;
                            byte[] hfsPlain = (byte[])reserved.Submodes.Clone();
                            foreach (var range in hfsRanges) Array.Fill(hfsPlain, (byte)8, range.Start, range.Count);
                            yield return reserved with { Name = reserved.Name + "; classic HFS partition DATA stream", Submodes = hfsPlain };
                        }
                    }
                }

                IEnumerable<XaSubmodeProfile> Reservations(XaSubmodeProfile profile)
                {
                    yield return profile;
                    if (emptyFileSectors.Length == 0) yield break;
                    foreach (byte marker in new byte[] { 0x89, 0x88 })
                    {
                        byte[] emptyMarked = (byte[])profile.Submodes.Clone();
                        foreach (int lba in emptyFileSectors) emptyMarked[lba] = marker;
                        yield return profile with { Name = profile.Name + $"; reserved empty-file sectors {marker:X2}", Submodes = emptyMarked };
                    }
                }

                IEnumerable<XaSubmodeProfile> GenericBaseMaps()
                {
                    // EOF flags can be 150 sectors before the file ends. Only the flags move: file data, sector addresses
                    // and the blank tail do not. The offset does not prove its cause. Retain this as a hash-verified
                    // hypothesis, not an ID rule.
                    if (fileEnds.Length > 0 && fileEnds.All(end => end >= 150))
                    {
                        byte[] shifted = new byte[sectors];
                        Array.Fill(shifted, (byte)8);
                        int lastFileEnd = fileEnds.Max() + 1;
                        Array.Clear(shifted, lastFileEnd, sectors - lastFileEnd);
                        foreach (int end in fileEnds) shifted[end - 150] = 0x88;
                        yield return new("DATA with EOF flags offset -150 sectors and zero-submode tail",
                            shifted, volumeSectors, fileEnds, recordEnds);
                    }
                    foreach (var (label, map) in new[] { ("Legacy", Legacy()), ("Roxio", Roxio()) })
                    {
                        yield return new(label, map, volumeSectors, fileEnds, recordEnds);
                        yield return new(label + " with descriptor terminator EOF", TerminatorEof(map), volumeSectors, fileEnds, recordEnds);
                        yield return new(label + " with namespace directory closing markers", NamespaceClosures(map), volumeSectors, fileEnds, recordEnds);
                        yield return new(label + " with namespace/descriptor closing markers", TerminatorEof(NamespaceClosures(map)), volumeSectors, fileEnds, recordEnds);
                        if (volumeSectors > 0 && volumeSectors < sectors)
                        {
                            byte[] postVolume = (byte[])map.Clone();
                            Array.Fill(postVolume, (byte)8, volumeSectors, sectors - volumeSectors);
                            yield return new(label + " with DATA post-volume region", postVolume, volumeSectors, fileEnds, recordEnds);
                            yield return new(label + " with DATA post-volume region and terminator EOF", TerminatorEof(postVolume), volumeSectors, fileEnds, recordEnds);
                        }
                    }
                    // Buffered writers can flush a nearly full directory page
                    // before the final EOF-marked write. These are alternative
                    // capacity hypotheses, never a formatter-ID assertion.
                    foreach (byte background in new byte[] { 0, 8 })
                    foreach (byte system in new byte[] { 0, 8 })
                    foreach (int threshold in new[] { 8192, 16384, 32768, 65536, 131072 })
                    foreach (int directory in new[] { 1, 14, 15 })
                    {
                        byte[] smallAligned = Flexible(background, system, 0x89, directory, 1, 9, smallAlignedThreshold: threshold);
                        string label = $"Small aligned file EOF threshold {threshold}: gaps {background:X2}, system {system:X2}, directory {directory}";
                        yield return new(label, smallAligned, volumeSectors, fileEnds, recordEnds);
                        yield return new(label + "; terminator EOF", TerminatorEof(smallAligned), volumeSectors, fileEnds, recordEnds);
                    }
                    foreach (byte background in new byte[] { 0, 8 })
                    foreach (byte system in new byte[] { 0, 8 })
                    foreach (byte end in new byte[] { 0x89, 0x88 })
                    foreach (int directory in new[] { 14, 15 })
                    foreach (int table in new[] { 1, 4 })
                    {
                        byte[] buffered = Flexible(background, system, end, directory, table, 9);
                        string label = $"Buffered directory closing: gaps {background:X2}, system {system:X2}, file end {end:X2}, directory {directory}, table {table}";
                        yield return new(label, buffered, volumeSectors, fileEnds, recordEnds);
                        yield return new(label + "; terminator EOF", TerminatorEof(buffered), volumeSectors, fileEnds, recordEnds);
                    }
                    byte[] oneBlank = Legacy();
                    foreach (var d in directories.Values)
                        if (d.Count > 0 && d.OccupiedCount == d.Count - 1) oneBlank[d.Start + d.Count - 1] = 0x89;
                    yield return new("Legacy one-blank-directory-sector closing marker", oneBlank, volumeSectors, fileEnds, recordEnds);
                    yield return new("Legacy one-blank-directory-sector and descriptor closing markers", TerminatorEof(oneBlank), volumeSectors, fileEnds, recordEnds);
                    // Uniform bases participate in split-tail combinations too;
                    // the uniform submode search alone supports only a Form 2 suffix.
                    foreach (byte mode in new byte[] { 0, 8 })
                    {
                        byte[] uniform = new byte[sectors]; Array.Fill(uniform, mode);
                        yield return new($"Uniform Form 1 {mode:X2} with split-tail support", uniform, volumeSectors, fileEnds, recordEnds);
                    }
                    foreach (byte background in new byte[] { 0, 8 })
                    foreach (byte system in new byte[] { 0, 8 })
                    foreach (byte end in new byte[] { 0x89, 0x88 })
                    foreach (int directory in new[] { 1, 3, 8, 9, 10, 11, 12, 13 })
                    foreach (int table in new[] { 1, 4 })
                        yield return new($"End-marked metadata, terminator EOF: gaps {background:X2}, system {system:X2}, file end {end:X2}, directory {directory}, table {table}",
                            TerminatorEof(Flexible(background, system, end, directory, table, 9)), volumeSectors, fileEnds, recordEnds);
                    foreach (byte background in new byte[] { 0, 8 })
                    foreach (byte system in new byte[] { 0, 8 })
                    foreach (int directory in new[] { 1, 3, 8, 9, 10, 11, 12, 13 })
                    {
                        byte[] partial = Flexible(background, system, 0x89, directory, 1, 9, partialOnly: true);
                        yield return new($"Partial-sector file EOF: gaps {background:X2}, system {system:X2}, directory {directory}", partial, volumeSectors, fileEnds, recordEnds);
                        yield return new($"Partial-sector file EOF with terminator EOF: gaps {background:X2}, system {system:X2}, directory {directory}", TerminatorEof(partial), volumeSectors, fileEnds, recordEnds);
                    }
                    yield return new("Zero system/descriptors, plain metadata, DATA/EOF files",
                        Flexible(8, 0, 0x88, 6, 0, 0), volumeSectors, fileEnds, recordEnds);
                    byte[] eorOnly = new byte[sectors];
                    foreach (var (lba, _) in descriptors) eorOnly[lba] = 1;
                    foreach (var table in tables) Array.Fill(eorOnly, (byte)0x81, table.Start, table.Count);
                    foreach (var file in files) if (file.Count > 0) eorOnly[file.Start + file.Count - 1] = 0x81;
                    foreach (var d in directories.Values) Array.Fill(eorOnly, (byte)0x81, d.Start, d.Count);
                    yield return new("Zero data with EOR/EOF metadata and file endings", TerminatorEof(eorOnly), volumeSectors, fileEnds, recordEnds);
                    foreach (byte system in new byte[] { 0, 8, 0x89 })
                    foreach (byte end in new byte[] { 0x88, 0x89 })
                    {
                        byte[] metadataEor = Flexible(8, system, end, 6, 0, 9);
                        foreach (var d in directories.Values)
                        {
                            Array.Fill(metadataEor, (byte)9, d.Start, d.Count);
                            if (d.Count > 0) metadataEor[d.Start + d.Count - 1] = 0x89;
                        }
                        yield return new($"EOR directory sectors, system {system:X2}, file end {end:X2}", TerminatorEof(metadataEor), volumeSectors, fileEnds, recordEnds);
                    }
                    if (blankSystemArea)
                    foreach (byte background in new byte[] { 0, 8 })
                    foreach (byte end in new byte[] { 0x88, 0x89 })
                    foreach (int directory in new[] { 0, 1 })
                        yield return new($"Blank Form 2 system area; gaps {background:X2}, file end {end:X2}, directory {directory}",
                            TerminatorEof(Flexible(background, 0x20, end, directory, 1, 9)), volumeSectors, fileEnds, recordEnds);
                }

                byte[] TerminatorEof(byte[] source)
                {
                    byte[] result = (byte[])source.Clone();
                    foreach (var (lba, data) in descriptors) if (data[0] == 255) result[lba] |= 0x80;
                    return result;
                }
            }

            byte[] NamespaceClosures(byte[] source)
            {
                byte[] result = (byte[])source.Clone();
                foreach (var root in roots)
                {
                    int last = -1;
                    var seen = new HashSet<int>();
                    var pending = new Stack<XaDirectory>(); pending.Push(root);
                    while (pending.TryPop(out var d))
                    {
                        if (!seen.Add(d.Start)) continue;
                        if (d.Count > 0) last = Math.Max(last, d.Start + d.Count - 1);
                        foreach (var child in d.Children) pending.Push(child);
                    }
                    if (last >= 0) result[last] = 0x89;
                }
                return result;
            }

            byte[] Flexible(byte background, byte system, byte fileEnd, int directoryPolicy, int tablePolicy, byte descriptor, bool partialOnly = false, int smallAlignedThreshold = 0)
            {
                byte[] modes = new byte[sectors];
                Array.Fill(modes, background);
                Array.Fill(modes, system, 0, Math.Min(16, sectors));
                foreach (var (lba, _) in descriptors) modes[lba] = descriptor;
                foreach (var table in tables)
                {
                    Array.Fill(modes, (byte)8, table.Start, table.Count);
                    if (table.Count > 0)
                    {
                        if (tablePolicy == 4) Array.Fill(modes, (byte)0x89, table.Start, table.Count);
                        else if (tablePolicy == 3) Array.Fill(modes, (byte)9, table.Start, table.Count);
                        else if (tablePolicy != 0) modes[table.Start + table.Count - 1] = tablePolicy == 1 ? (byte)0x89 : (byte)9;
                    }
                }
                foreach (var file in files)
                {
                    Array.Fill(modes, (byte)8, file.Start, file.Count);
                    bool plainEnd = partialOnly && !partialFiles.Contains(file) ||
                        smallAlignedThreshold > 0 && file.Count > 0 && fileLengths[file].All(bytes => bytes % CookedSectorSize == 0 && bytes <= smallAlignedThreshold);
                    if (file.Count > 0) modes[file.Start + file.Count - 1] = plainEnd ? (byte)8 : fileEnd;
                }
                foreach (var d in directories.Values)
                {
                    Array.Fill(modes, (byte)8, d.Start, d.Count);
                    if (d.Count == 0) continue;
                    int span = d.Count;
                    if ((directoryPolicy is 3 or 9 or 13) && !d.Primary && primarySizes.TryGetValue(Signature(d, new HashSet<int>()), out var sizes) && sizes.Length == 1)
                        span = sizes[0];
                    switch (directoryPolicy)
                    {
                        case 0: if (d.LastSectorHasData) modes[d.Start + d.Count - 1] = 0x89; break;
                        case 1: modes[d.Start + d.Count - 1] = 0x89; break;
                        case 2: case 3: case 13:
                            if (span > 1 && span <= d.Count) modes[d.Start] = modes[d.Start + span - 1] = 0x89;
                            break;
                        case 4: modes[d.Start + d.Count - 1] = 9; break;
                        case 5: Array.Fill(modes, (byte)9, d.Start, d.Count); break;
                        case 7: Array.Fill(modes, (byte)0x89, d.Start, d.Count); break;
                        case 8: case 9:
                            if (span > 0 && span <= d.Count) modes[d.Start] = modes[d.Start + span - 1] = 0x89;
                            break;
                        case 10:
                            if (d.OccupiedCount > 0) modes[d.Start] = modes[d.Start + d.OccupiedCount - 1] = 0x89;
                            break;
                        case 11:
                            if (d.OccupiedCount > 0) modes[d.Start + d.OccupiedCount - 1] = 0x89;
                            break;
                        case 14: case 15:
                            int free = d.LastRecordEnd > 0 ? (CookedSectorSize - d.LastRecordEnd % CookedSectorSize) % CookedSectorSize : 0;
                            int minimum = directoryPolicy == 14 ? 34 : d.LastRecordLength;
                            if (d.LastSectorHasData && free >= minimum && minimum > 0)
                                modes[d.Start + d.Count - 1] = 0x89;
                            break;
                        // 6: plain data submode, including allocated padding.
                    }
                }
                if (directoryPolicy is 12 or 13) modes = NamespaceClosures(modes);
                return modes;
            }

            // Explicit non-null parameters avoid older C# nullable-flow warnings
            // for collections captured through the deferred local iterators.
            byte[] Build(bool roxiov5, List<(int Lba, byte[] Data)> descriptorData,
                HashSet<(int Start, int Count)> tableData, HashSet<(int Start, int Count)> fileData,
                Dictionary<int, XaDirectory> directoryData, Dictionary<string, int[]> primarySizeData)
            {
                byte[] modes = new byte[sectors];
                foreach (var (lba, _) in descriptorData) modes[lba] = 0x09;
                foreach (var table in tableData)
                {
                    Array.Fill(modes, (byte)0x08, table.Start, table.Count);
                    if (!roxiov5 && table.Count > 0) modes[table.Start + table.Count - 1] = 0x89;
                }
                foreach (var file in fileData)
                {
                    ct.ThrowIfCancellationRequested();
                    Array.Fill(modes, (byte)0x08, file.Start, file.Count);
                    if (file.Count > 0) modes[file.Start + file.Count - 1] = roxiov5 ? (byte)0x88 : (byte)0x89;
                }
                foreach (var directory in directoryData.Values)
                {
                    Array.Fill(modes, (byte)0x08, directory.Start, directory.Count);
                    if (roxiov5)
                    {
                        int span = directory.Count;
                        if (!directory.Primary && primarySizeData.TryGetValue(Signature(directory, new HashSet<int>()), out var sizes) && sizes.Length == 1)
                            span = sizes[0];
                        if (span > 1 && span <= directory.Count)
                        {
                            modes[directory.Start] = 0x89;
                            modes[directory.Start + span - 1] = 0x89;
                        }
                    }
                    else if (directory.Count > 0 && directory.LastSectorHasData)
                        modes[directory.Start + directory.Count - 1] = 0x89;
                }
                return modes;
            }

            async Task<List<(int Start, int Count)>> ReadHfsRanges()
            {
                var result = new List<(int Start, int Count)>();
                if (systemPayload[0] != (byte)'E' || systemPayload[1] != (byte)'R' ||
                    BinaryPrimitives.ReadUInt16BigEndian(systemPayload.AsSpan(2)) != 512) return result;
                for (int offset = 512; offset + 512 <= systemPayload.Length; offset += 512)
                {
                    if (systemPayload[offset] != (byte)'P' || systemPayload[offset + 1] != (byte)'M' ||
                        Encoding.ASCII.GetString(systemPayload, offset + 48, 32).TrimEnd('\0', ' ') != "Apple_HFS") continue;
                    long startByte = BinaryPrimitives.ReadUInt32BigEndian(systemPayload.AsSpan(offset + 8)) * 512L;
                    long length = BinaryPrimitives.ReadUInt32BigEndian(systemPayload.AsSpan(offset + 12)) * 512L;
                    if (startByte < 16L * CookedSectorSize || length < 1536 || startByte + length > (long)sectors * CookedSectorSize) continue;
                    long mdbByte = startByte + 1024;
                    byte[] mdbSector = await Payload((int)(mdbByte / CookedSectorSize), CookedSectorSize);
                    int at = (int)(mdbByte % CookedSectorSize);
                    if (BinaryPrimitives.ReadUInt16BigEndian(mdbSector.AsSpan(at)) != 0x4244) continue;
                    int allocationCount = BinaryPrimitives.ReadUInt16BigEndian(mdbSector.AsSpan(at + 18));
                    uint allocationSize = BinaryPrimitives.ReadUInt32BigEndian(mdbSector.AsSpan(at + 20));
                    int allocationStart = BinaryPrimitives.ReadUInt16BigEndian(mdbSector.AsSpan(at + 28));
                    if (allocationCount == 0 || allocationSize < 512 || allocationSize > 1024 * 1024 ||
                        allocationSize % 512 != 0 || allocationStart < 3 ||
                        allocationStart * 512L + allocationCount * (long)allocationSize > length) continue;
                    int first = (int)(startByte / CookedSectorSize);
                    int end = (int)((startByte + length + CookedSectorSize - 1) / CookedSectorSize);
                    result.Add((first, end - first));
                }
                return result;
            }

            async Task<List<(int Start, int Count)>> ReadBlankMetadataGaps()
            {
                var result = new List<(int Start, int Count)>();
                var metadata = tables.Concat(directories.Values.Select(d => (d.Start, d.Count))).Where(r => r.Count > 0).ToArray();
                if (metadata.Length == 0) return result;
                int first = metadata.Min(r => r.Start), end = metadata.Max(r => r.Start + r.Count), cursor = first;
                var occupied = metadata.Concat(files.Where(f => f.Count > 0)).Concat(descriptors.Select(d => (Start: d.Lba, Count: 1)))
                    .Where(r => r.Start < end && r.Start + r.Count > first).OrderBy(r => r.Start);
                foreach (var range in occupied)
                {
                    if (range.Start > cursor) await Gap(cursor, Math.Min(end, range.Start) - cursor);
                    cursor = Math.Max(cursor, Math.Min(end, range.Start + range.Count));
                }
                if (cursor < end) await Gap(cursor, end - cursor);
                return result;

                async Task Gap(int start, int count)
                {
                    // Keep the same bounded metadata-read size as the directory parser.
                    if (count <= 0 || count > 16 * 1024 * 1024 / CookedSectorSize) return;
                    byte[] data = await Payload(start, count * CookedSectorSize);
                    if (data.AsSpan().IndexOfAnyExcept((byte)0) < 0) result.Add((start, count));
                }
            }

            async Task<byte[]> Payload(int start, int bytes)
            {
                ct.ThrowIfCancellationRequested();
                if (bytes < 0 || bytes > 16 * 1024 * 1024) throw new InvalidDataException("XA directory extent is too large.");
                int count = SectorCount(bytes);
                CheckRange(start, count);
                byte[] raw = new byte[count * RawSectorSize];
                input.Position = (long)start * RawSectorSize;
                await ReadExactlyAsync(input, raw, ct);
                return ExtractXaProfilePayload(raw, bytes);
            }

            async Task<XaDirectory> ReadDirectory(int start, int bytes, bool primary, int depth)
            {
                if (depth > 128) throw new InvalidDataException("XA directory tree is too deep.");
                if (directories.TryGetValue(start, out var existing)) return existing;
                byte[] data = await Payload(start, bytes);
                int count = SectorCount(bytes);
                bool lastHasData = count > 0 && data.AsSpan((count - 1) * CookedSectorSize).IndexOfAnyExcept((byte)0) >= 0;
                int occupied = count;
                while (occupied > 0 && data.AsSpan((occupied - 1) * CookedSectorSize).IndexOfAnyExcept((byte)0) < 0) occupied--;
                var directory = new XaDirectory(start, count, primary, lastHasData, occupied);
                directories.Add(start, directory);
                int offset = 0;
                while (offset < data.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    int length = data[offset];
                    if (length == 0) { offset = (offset / CookedSectorSize + 1) * CookedSectorSize; continue; }
                    if (length < 34 || offset + length > data.Length || data[offset + 32] > length - 33)
                        throw new InvalidDataException("Invalid ISO9660 directory record in XA profile.");
                    int nameLength = data[offset + 32];
                    directory.LastRecordEnd = offset + length;
                    directory.LastRecordLength = length;
                    if (nameLength > 1 || data[offset + 33] > 1)
                    {
                        int size = Le32(data, offset + 10);
                        bool isDirectory = (data[offset + 25] & 2) != 0;
                        uint location = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 2, 4));
                        long physical = location == 0 ? 0 : (long)location - addressBias;
                        // An empty ordinary file allocates no sectors. Some mastering
                        // tools leave an arbitrary unsigned address in its record. Do
                        // not let that address discard otherwise valid XA hypotheses;
                        // retain in-range empty allocations for the existing profiles.
                        if (!isDirectory && size == 0 && (physical < 0 || physical > sectors))
                        {
                            offset += length;
                            continue;
                        }
                        int lba = checked((int)physical);
                        // Later tracks can supply entire files, never part of a file or filesystem metadata.
                        if (bridge && !isDirectory && size > 0 && lba >= sectors &&
                            (long)lba + SectorCount(size) <= volumeSectors)
                        {
                            externalFiles = true;
                            offset += length;
                            continue;
                        }
                        CheckRange(lba, SectorCount(size));
                        if (isDirectory)
                            directory.Children.Add(await ReadDirectory(lba, size, primary, depth + 1));
                        else
                        {
                            files.Add((lba, SectorCount(size)));
                            directory.Files.Add((lba, size));
                        }
                    }
                    offset += length;
                }
                return directory;
            }

            void CheckRange(int start, int count)
            {
                if (start < 0 || count < 0 || (long)start + count > sectors)
                    throw new InvalidDataException("XA filesystem extent is outside the target track.");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException or EndOfStreamException)
        {
            activity?.Report($"Skipping filesystem XA profiles: {ex.Message}");
            return [];
        }

        static int Le32(byte[] bytes, int offset) => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4)));
        static int Be32(byte[] bytes, int offset) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4)));
        static int SectorCount(int bytes) => checked((int)(((long)bytes + CookedSectorSize - 1) / CookedSectorSize));
        static string Signature(XaDirectory node, HashSet<int> active)
        {
            if (node.Signature is not null) return node.Signature;
            if (!active.Add(node.Start)) throw new InvalidDataException("XA directory tree contains a cycle.");
            string value = string.Join(',', node.Files.OrderBy(f => f.Start).ThenBy(f => f.Bytes).Select(f => $"{f.Start}/{f.Bytes}")) + "|" +
                           string.Join(',', node.Children.Select(c => Signature(c, active)).Order(StringComparer.Ordinal));
            active.Remove(node.Start);
            return node.Signature = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
        }
    }

    private static byte[] ExtractXaProfilePayload(byte[] raw, int bytes)
    {
        byte[] data = new byte[bytes];
        for (int offset = 0; offset < bytes; offset += CookedSectorSize)
            raw.AsSpan(offset / CookedSectorSize * RawSectorSize + 24, Math.Min(CookedSectorSize, bytes - offset)).CopyTo(data.AsSpan(offset));
        return data;
    }
}

