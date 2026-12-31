using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal const string GenericNamingCandidate = "Generic hash-trial naming candidate";
    private sealed record NamingRecord(string Name, uint Start, long Bytes, bool Directory, int Ordinal, int Offset);
    private sealed class NamingNode
    {
        internal List<NamingRecord> Records { get; } = [];
        internal Dictionary<uint, NamingNode> Children { get; } = [];
    }
    private sealed record NamingSource(string Path, string Name, bool Directory, long Bytes);
    private sealed record PrefixNamingProfile(int Width, bool FirstDot, bool FullLeaf, char? InvalidReplacement, bool EmptyExtensionDot);

    internal static IReadOnlyList<Dictionary<string, SkeletonSourceMatch>> BuildGenericNamingPlans(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, CancellationToken token)
    {
        try { return BuildGenericNamingPlansCore(inspection, matches, sourceDirectory, token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            // Unsupported/inaccessible geometry supplies no new model. Existing
            // source matches and the other recovery families remain available.
            return [];
        }
    }

    private static IReadOnlyList<Dictionary<string, SkeletonSourceMatch>> BuildGenericNamingPlansCore(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) || !Directory.Exists(sourceDirectory)) return [];
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[]? Payload(long lba)
        {
            if (lba < 0 || lba >= inspection.SectorCount || (lba + 1) * inspection.SectorSize > input.Length) return null;
            var raw = new byte[inspection.SectorSize]; input.Position = lba * inspection.SectorSize; input.ReadExactly(raw);
            if (raw.Length == 2048) return raw;
            int user = GetRawPayloadKind(raw) switch { RawSectorPayloadKind.Mode1 => 16, RawSectorPayloadKind.Mode2Form1 => 24, _ => -1 };
            return user < 0 ? null : raw.AsSpan(user, 2048).ToArray();
        }
        int nodes = 0; long allocated = 0;
        NamingNode? ReadNode(uint start, long bytes, HashSet<uint> ancestors, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 64 || nodes++ > 4096 || bytes < 34 || bytes > 32 * 1024 * 1024 ||
                allocated + bytes > 128 * 1024 * 1024 || !ancestors.Add(start)) return null;
            allocated += bytes;
            var data = new byte[(int)bytes];
            for (int p = 0; p < data.Length; p += 2048)
            {
                var sector = Payload(start + p / 2048L); if (sector is null) return null;
                sector.AsSpan(0, Math.Min(2048, data.Length - p)).CopyTo(data.AsSpan(p));
            }
            uint Le(int p) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
            uint Be(int p) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
            if (data[0] < 34 || data[32] != 1 || data[33] != 0 || (data[25] & 2) == 0 ||
                Le(2) != start || Be(6) != start || Le(10) != bytes || Be(14) != bytes) return null;
            var node = new NamingNode(); int ordinal = 0;
            for (int p = 0; p < data.Length;)
            {
                token.ThrowIfCancellationRequested(); int length = data[p];
                if (length == 0) { p = (p / 2048 + 1) * 2048; continue; }
                if (length < 34 || p + length > data.Length || p % 2048 + length > 2048 ||
                    data[p + 32] == 0 || 33 + data[p + 32] > length || Le(p + 2) != Be(p + 6) || Le(p + 10) != Be(p + 14)) return null;
                bool special = data[p + 32] == 1 && data[p + 33] <= 1;
                if (!special)
                {
                    // Extended attributes/interleaving/associated records are not inferred.
                    if (data[p + 1] != 0 || data[p + 26] != 0 || data[p + 27] != 0 || (data[p + 25] & 0x84) != 0) return null;
                    node.Records.Add(new(Encoding.Latin1.GetString(data, p + 33, data[p + 32]), Le(p + 2), Le(p + 10),
                        (data[p + 25] & 2) != 0, ordinal, p));
                }
                ordinal++; p += length;
            }
            foreach (var record in node.Records.Where(r => r.Directory))
            {
                var child = ReadNode(record.Start, record.Bytes, new(ancestors), depth + 1);
                if (child is null || !node.Children.TryAdd(record.Start, child)) return null;
            }
            return node;
        }
        NamingNode? primary = null, joliet = null;
        for (int lba = 16; lba < Math.Min(64, inspection.SectorCount); lba++)
        {
            var descriptor = Payload(lba); if (descriptor is null || !descriptor.AsSpan(1, 5).SequenceEqual("CD001"u8)) break;
            if (descriptor[0] == 255) break;
            bool isPrimary = descriptor[0] == 1;
            bool isJoliet = descriptor[0] == 2 && descriptor[88] == '%' && descriptor[89] == '/' && descriptor[90] is 0x40 or 0x43 or 0x45;
            if (!isPrimary && !isJoliet) continue;
            var tree = ReadNode(BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(158)),
                BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(166)), [], 0);
            if (isPrimary) primary ??= tree; else joliet ??= tree;
        }
        if (primary is null) return [];
        var signatures = new Dictionary<NamingNode, string>();
        string Signature(NamingNode node)
        {
            if (signatures.TryGetValue(node, out var cached)) return cached;
            var parts = node.Records.Where(r => !r.Directory && r.Bytes > 0).Select(r => $"{r.Start}:{r.Bytes}")
                .Concat(node.Children.Values.Select(Signature)).Order(StringComparer.Ordinal).ToArray();
            return signatures[node] = parts.Length == 0 ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts))));
        }
        var entryMap = inspection.Entries.Where(e => !e.IsSpecial && e.CanRestore && !e.ContainsMode2Form2 &&
                e.Extents is not { Count: > 1 } && (e.IsoFileFlags & 0x86) == 0)
            .GroupBy(e => (Start: e.IsoRecordExtentLba ?? e.ExtentLba, e.DataLength)).ToDictionary(g => g.Key, g => g.ToArray());
        var sourceCache = new Dictionary<string, NamingSource[]>(GetPathComparer());
        NamingSource[] Sources(string parent)
        {
            if (sourceCache.TryGetValue(parent, out var found)) return found;
            var paths = Directory.EnumerateFileSystemEntries(parent).Take(20001).ToArray();
            if (paths.Length > 20000) return sourceCache[parent] = [];
            return sourceCache[parent] = paths.Where(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0)
                .Select(p => new NamingSource(p, DiscExtractionHostNames.Decode(Path.GetFileName(p)), Directory.Exists(p), File.Exists(p) ? new FileInfo(p).Length : 0)).ToArray();
        }
        var plans = new List<Dictionary<string, SkeletonSourceMatch>>();
        var prefixProfiles = new Dictionary<string, PrefixNamingProfile>(StringComparer.Ordinal);
        // Bounded projections, not writer/version or title selectors. Keep both
        // dot conventions and empty-extension alternatives for mixed evidence.
        foreach (bool firstDot in new[] { false, true })
        foreach (int width in new[] { 2, 3 })
        foreach (bool emptyDot in new[] { false, true })
            prefixProfiles[$"prefix-{width}-{firstDot}-{emptyDot}-preserve"] = new(width, firstDot, false, null, emptyDot);
        foreach (bool firstDot in new[] { false, true })
        foreach (bool fullLeaf in new[] { false, true })
        foreach (char replacement in new[] { '0', '_' })
        foreach (bool emptyDot in new[] { false, true })
            prefixProfiles[$"prefix-3-{firstDot}-{fullLeaf}-{replacement}-{emptyDot}"] = new(3, firstDot, fullLeaf, replacement, emptyDot);
        string[] models = new[] { "encoded-prefix2", "joliet-offset32", "legacy-encoding", "imapi-hex", "imapi-hex-zero-tail",
            "nero-shared", "nero-shared-reserved", "uppercase-expand", "ascii-accent-fold", "ascii-underscore", "ascii-delete" }
            .Concat(prefixProfiles.Keys).ToArray();
        // Exact captured primary-byte comparisons additionally support GBK and
        // a CP866 Cyrillic short-prefix alternative. They remain hash trials;
        // no language, country, title or application string selects a page.
        foreach (int page in new[] { 932, 850, 1252, 437, 936, 866 })
        foreach (string model in models)
        foreach (int orderKind in model.StartsWith("imapi", StringComparison.Ordinal) ? new[] { 0, 1, 2 } :
                     model.StartsWith("nero-shared", StringComparison.Ordinal) ? new[] { 2 } : new[] { 0 })
        {
            token.ThrowIfCancellationRequested();
            bool allocator = model.StartsWith("imapi", StringComparison.Ordinal) || model.StartsWith("nero-shared", StringComparison.Ordinal);
            bool asciiProjection = model.StartsWith("ascii-", StringComparison.Ordinal) || model == "uppercase-expand";
            if ((allocator || asciiProjection) && page != 1252) continue;
            var encoding = Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var proposed = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(GetPathComparer()); bool changed = false, meaningful = false;
            string? Encoded(string name)
            {
                Encoding activeEncoding = encoding ?? throw new InvalidOperationException("The naming candidate has no encoding.");
                if (model == "uppercase-expand") name = name.Replace("ß", "SS", StringComparison.Ordinal).Replace("ẞ", "SS", StringComparison.Ordinal);
                if (model == "ascii-accent-fold") name = new string(name.Normalize(NormalizationForm.FormD)
                    .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
                name = name.ToUpperInvariant();
                if (model == "ascii-underscore") name = new string(name.Select(c => c < 128 ? c : '_').ToArray());
                if (model == "ascii-delete") name = new string(name.Where(c => c < 128).ToArray());
                try { return Encoding.Latin1.GetString(activeEncoding.GetBytes(name)); }
                catch (EncoderFallbackException) { return null; }
            }
            (string Stem, string Extension) Split(string name, bool directory)
            {
                name = StripIsoVersionForMatching(name); int dot = directory ? -1 : name.LastIndexOf('.');
                return dot < 0 ? (name, "") : (name[..dot], name[(dot + 1)..]);
            }
            string? Project(NamingSource source, NamingRecord target, int? offset, string? allocatedAlias)
            {
                if (allocator) return allocatedAlias;
                if (prefixProfiles.TryGetValue(model, out var profile))
                {
                    if (target.Ordinal < 2 || target.Ordinal - 1 > 65535) return null;
                    string name = StripIsoVersionForMatching(source.Name).ToUpperInvariant();
                    int dot = source.Directory ? -1 : profile.FirstDot ? name.IndexOf('.') : name.LastIndexOf('.');
                    string baseName = dot < 0 ? name : name[..dot], extensionPart = dot < 0 ? "" : name[(dot + 1)..];
                    string head = profile.FullLeaf ? name : baseName;
                    string? EncodePart(string part)
                    {
                        if (profile.InvalidReplacement is char replacement)
                            part = new string(part.Select(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' ? c : replacement).ToArray());
                        return Encoded(part);
                    }
                    string? headBytes = EncodePart(head), extensionBytes = EncodePart(extensionPart);
                    if (headBytes is null || extensionBytes is null) return null;
                    headBytes = headBytes[..Math.Min(profile.Width, headBytes.Length)];
                    extensionBytes = extensionBytes[..Math.Min(3, extensionBytes.Length)];
                    try
                    {
                        encoding.GetString(Encoding.Latin1.GetBytes(headBytes));
                        encoding.GetString(Encoding.Latin1.GetBytes(extensionBytes));
                    }
                    catch (DecoderFallbackException) { return null; }
                    string suffix = extensionBytes.Length > 0 ? "." + extensionBytes :
                        profile.EmptyExtensionDot && !source.Directory ? "." : "";
                    return headBytes + "_" + (target.Ordinal - 1).ToString("X4", CultureInfo.InvariantCulture) + suffix;
                }
                var (stem, extension) = Split(source.Name, source.Directory);
                string? encoded = Encoded(stem), ext = Encoded(extension); if (encoded is null || ext is null) return null;
                string tail = ext.Length == 0 ? "" : "." + ext[..Math.Min(3, ext.Length)];
                if (model == "encoded-prefix2")
                {
                    if (encoded.Length < 2 || target.Ordinal < 2 || target.Ordinal - 1 > 65535) return null;
                    // Do not split a CP932 double-byte character at the boundary.
                    try { encoding.GetString(Encoding.Latin1.GetBytes(encoded[..2])); } catch (DecoderFallbackException) { return null; }
                    return encoded[..2] + "_" + (target.Ordinal - 1).ToString("X4", CultureInfo.InvariantCulture) + tail;
                }
                if (model == "joliet-offset32")
                {
                    if (offset is null) return null;
                    string counter = (offset.Value / 32).ToString("X", CultureInfo.InvariantCulture);
                    string clean = new(encoded.Where(c => c != ' ').Select(c => c < 128 && "*?<>|\"+=,;[]:/\\.".Contains(c) ? '_' : c).ToArray());
                    return clean[..Math.Min(clean.Length, Math.Max(0, 7 - counter.Length))] + "~" + counter + tail;
                }
                return encoded + (ext.Length == 0 ? "" : "." + ext);
            }
            bool LegacyShortPrefix(NamingSource source, string leaf)
            {
                if (model != "legacy-encoding") return false;
                var (stem, ext) = Split(source.Name, source.Directory);
                var (targetStem, targetExt) = Split(leaf, source.Directory);
                string? encoded = Encoded(stem), extension = Encoded(ext);
                var alias = Regex.Match(targetStem, @"^(?<prefix>.+)~[0-9]+$", RegexOptions.CultureInvariant);
                if (encoded is null || extension is null || !alias.Success) return false;
                string prefix = alias.Groups["prefix"].Value;
                if (!prefix.Any(c => c >= 128) || !encoded.StartsWith(prefix, StringComparison.Ordinal)) return false;
                try { encoding.GetString(Encoding.Latin1.GetBytes(prefix)); } catch (DecoderFallbackException) { return false; }
                return targetExt == extension[..Math.Min(3, extension.Length)];
            }
            bool Walk(NamingNode targetNode, NamingNode? supplementary, string sourceParent, int depth)
            {
                token.ThrowIfCancellationRequested(); if (depth > 64) return false;
                var sources = Sources(sourceParent);
                var aliases = new Dictionary<string, string>(GetPathComparer());
                if (allocator)
                {
                    if (sources.Length != targetNode.Records.Count) return false;
                    bool neroShared = model.StartsWith("nero-shared", StringComparison.Ordinal);
                    var ordinary = new Dictionary<string, (string Stem, string Tail, string Alias)>(GetPathComparer());
                    foreach (var source in sources)
                    {
                        var (stem, ext) = Split(source.Name, source.Directory);
                        if ((stem + ext).Any(c => c >= 128)) return false;
                        string Clean(string s) => new(s.ToUpperInvariant().Where(c => neroShared || c != ' ')
                            .Select(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' ? c : '_').ToArray());
                        stem = Clean(stem); ext = Clean(ext);
                        string tail = ext.Length == 0 ? "" : "." + ext[..Math.Min(3, ext.Length)];
                        ordinary[source.Path] = (stem, tail, stem[..Math.Min(8, stem.Length)] + tail);
                    }
                    var reserved = ordinary.Values.Select(v => v.Alias).ToHashSet(StringComparer.Ordinal);
                    bool noAllocationNeeded = reserved.Count == sources.Length &&
                        targetNode.Records.All(r => reserved.Contains(StripIsoVersionForMatching(r.Name)));
                    if (noAllocationNeeded)
                    {
                        foreach (var source in sources) aliases[source.Path] = ordinary[source.Path].Alias;
                    }
                    else
                    {
                    var allocatedNames = new HashSet<string>(StringComparer.Ordinal); int counter = 1;
                    IEnumerable<NamingSource> ordered;
                    if (orderKind == 2)
                    {
                        // Payload extents can select order only after independent
                        // identity or unique residual sizes establish assignments.
                        // Do not use host enumeration or an earlier lexical guess.
                        var positions = new Dictionary<string, uint>(GetPathComparer());
                        foreach (var source in sources)
                        {
                            if (source.Directory || source.Bytes <= 0) return false; // no dependable data-order position
                            var anchors = matches.Values.Where(m => NeroIndependentMatch(m) && PathsEqual(m.SourcePath, source.Path)).ToArray();
                            if (anchors.Length == 1) positions[source.Path] = anchors[0].Entry.IsoRecordExtentLba ?? anchors[0].Entry.ExtentLba;
                            else
                            {
                                var sameSize = targetNode.Records.Where(r => !r.Directory && r.Bytes == source.Bytes).ToArray();
                                if (source.Bytes <= 0 || sameSize.Length != 1 || sources.Count(s => !s.Directory && s.Bytes == source.Bytes) != 1) return false;
                                positions[source.Path] = sameSize[0].Start;
                            }
                        }
                        if (positions.Values.Distinct().Count() != positions.Count) return false;
                        ordered = sources.OrderBy(s => positions[s.Path]);
                    }
                    else ordered = sources.OrderBy(s => s.Name, orderKind == 0 ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
                        .ThenBy(s => s.Name, StringComparer.Ordinal);
                    foreach (var source in ordered)
                    {
                        var (stem, tail, initial) = ordinary[source.Path];
                        string alias = initial;
                        if (allocatedNames.Contains(alias))
                        {
                            if (neroShared)
                            {
                                // A shared shortened spelling may belong to a
                                // different ordinary eight-character family.
                                int rank = 2;
                                do
                                {
                                    token.ThrowIfCancellationRequested();
                                    string suffix = (rank++).ToString(CultureInfo.InvariantCulture);
                                    alias = stem[..Math.Min(stem.Length, Math.Max(0, 8 - suffix.Length))] + suffix + tail;
                                }
                                while (allocatedNames.Contains(alias) || model == "nero-shared-reserved" && reserved.Contains(alias));
                            }
                            else
                            {
                            string count = (counter++).ToString("X", CultureInfo.InvariantCulture);
                            if (model == "imapi-hex-zero-tail") count = count.TrimEnd('0');
                            alias = stem[..Math.Min(stem.Length, Math.Max(0, 7 - count.Length))] + "~" + count + tail;
                            }
                        }
                        allocatedNames.Add(alias); aliases[source.Path] = alias;
                    }
                    }
                }
                foreach (var record in targetNode.Records)
                {
                    string leaf = StripIsoVersionForMatching(record.Name);
                    NamingNode? childSupplementary = null; int? offset = null;
                    if (supplementary is not null)
                    {
                        var counterparts = supplementary.Records.Where(r => r.Directory == record.Directory &&
                            (!record.Directory ? r.Start == record.Start && r.Bytes == record.Bytes :
                                targetNode.Children.TryGetValue(record.Start, out var p) && supplementary.Children.TryGetValue(r.Start, out var j) &&
                                Signature(p) is { Length: > 0 } signature && signature == Signature(j))).ToArray();
                        if (counterparts.Length == 1)
                        {
                            offset = counterparts[0].Offset;
                            if (record.Directory) supplementary.Children.TryGetValue(counterparts[0].Start, out childSupplementary);
                        }
                    }
                    var candidates = sources.Where(s => s.Directory == record.Directory && (s.Directory || s.Bytes == record.Bytes) &&
                        (Encoded(s.Name)?.Equals(leaf, StringComparison.Ordinal) == true ||
                         LegacyShortPrefix(s, leaf) ||
                         Project(s, record, offset, aliases.GetValueOrDefault(s.Path))?.Equals(leaf, StringComparison.Ordinal) == true)).ToArray();
                    if (candidates.Length != 1) return false;
                    var selected = candidates[0];
                    if (record.Directory)
                    {
                        meaningful |= leaf != Encoded(selected.Name) || selected.Name.Any(c => c >= 128);
                        if (!targetNode.Children.TryGetValue(record.Start, out var child) || !Walk(child, childSupplementary, selected.Path, depth + 1)) return false;
                        continue;
                    }
                    if (!entryMap.TryGetValue((record.Start, record.Bytes), out var entries) || entries.Length != 1 || !used.Add(selected.Path)) return false;
                    var entry = entries[0];
                    if (matches.TryGetValue(entry.Path, out var old) && NeroIndependentMatch(old) && !PathsEqual(old.SourcePath, selected.Path)) return false;
                    bool differs = !matches.TryGetValue(entry.Path, out old) || !PathsEqual(old.SourcePath, selected.Path);
                    if (differs)
                    {
                        changed = true;
                        proposed[entry.Path] = new(entry, selected.Path, "", false, $"{GenericNamingCandidate}: {model}, CP{page}",
                            NormalizeDicRelativePath(Path.GetRelativePath(sourceDirectory, selected.Path)));
                    }
                    meaningful |= leaf != Encoded(selected.Name) || selected.Name.Any(c => c >= 128);
                }
                return true;
            }
            if (!Walk(primary, joliet, sourceDirectory, 0) || !changed || !meaningful ||
                inspection.Entries.Any(e => e.CanRestore && e.RequiresSource && !e.IsEmpty && !proposed.ContainsKey(e.Path)) ||
                proposed.Values.Where(m => !m.Entry.IsSpecial).GroupBy(m => m.SourcePath, GetPathComparer()).Any(g => g.Count() > 1)) continue;
            if (!plans.Any(p => p.Count == proposed.Count && p.All(pair => proposed.TryGetValue(pair.Key, out var other) && PathsEqual(pair.Value.SourcePath, other.SourcePath)))) plans.Add(proposed);
        }
        return plans;
    }
}
