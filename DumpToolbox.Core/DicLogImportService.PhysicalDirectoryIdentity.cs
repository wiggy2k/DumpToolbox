using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    // The legacy path view remains available to all existing formatters. Native
    // short aliases need not be unique, so it cannot also serve as physical identity.
    private sealed class PrimaryDirectoryMetadataIndex : Dictionary<string, PrimaryDirectoryMetadata>
    {
        public PrimaryDirectoryMetadataIndex() : base(StringComparer.OrdinalIgnoreCase) { }
        public Dictionary<long, PrimaryDirectoryMetadata> Directories { get; } = [];
        public Dictionary<long, long> Parents { get; } = [];
        public HashSet<long> CompleteDirectories { get; } = [];
        public HashSet<long> ConflictingDirectories { get; } = [];
        public Dictionary<string, HashSet<long>> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<(long Extent, long Length, string Leaf), List<(long Parent, PrimaryDirectoryMetadata Metadata)>> Files { get; } = [];

        public void AddDirectory(long extent, long parent, PrimaryDirectoryMetadata metadata)
        {
            if (extent <= 0 || metadata.PrimaryDataLength is not > 0) return;
            string path = metadata.PrimaryPath!;
            if (!Paths.TryGetValue(path, out var extents)) Paths[path] = extents = [];
            extents.Add(extent);
            if (Directories.ContainsKey(extent))
            {
                // Multiple visible entries for one physical directory do not prove
                // which entry's clocks, flags or record position should be inherited.
                ConflictingDirectories.Add(extent);
                return;
            }
            Directories.Add(extent, metadata);
            Parents.Add(extent, parent);
        }

        public void AddFile(long parent, string leaf, PrimaryDirectoryMetadata metadata)
        {
            if (metadata.PrimaryExtentLba is not long extent || metadata.PrimaryDataLength is not > 0) return;
            var key = (extent, metadata.PrimaryDataLength.Value, leaf.ToUpperInvariant());
            if (!Files.TryGetValue(key, out var owners)) Files[key] = owners = [];
            owners.Add((parent, metadata));
        }

        public bool TryFile(long extent, long length, string path, out long parent, out PrimaryDirectoryMetadata metadata)
        {
            parent = 0; metadata = null!;
            string leaf = NormalizeIsoPath(path).Split('/').Last().ToUpperInvariant();
            if (!Files.TryGetValue((extent, length, leaf), out var owners) || owners.Count != 1 ||
                !CompleteDirectories.Contains(owners[0].Parent) || ConflictingDirectories.Contains(owners[0].Parent)) return false;
            (parent, metadata) = owners[0];
            return true;
        }
    }

    private static IReadOnlyDictionary<string, PrimaryDirectoryMetadata> BindPhysicalPrimaryDirectories(
        IReadOnlyList<DicFileRecord> files, IReadOnlyDictionary<string, PrimaryDirectoryMetadata>? legacy,
        JolietNamingVariation? variation)
    {
        var bindings = new Dictionary<string, PrimaryDirectoryMetadata>(StringComparer.OrdinalIgnoreCase);
        if (legacy is not PrimaryDirectoryMetadataIndex index || !index.Paths.Values.Any(v => v.Count > 1))
            return bindings;
        var witnessedExtents = new HashSet<long>();
        foreach (var file in files.Where(f => f.DataLength > 0))
        {
            string[] source = NormalizeIsoPath(file.Path, variation?.PreserveSourceNullSuffix == true).Trim('/').Split('/');
            string[] primary = NormalizeIsoPath(file.OriginalPath ?? file.Path).Trim('/').Split('/');
            if (source.Length != primary.Length ||
                !index.TryFile(file.ExtentLba, file.DataLength, file.OriginalPath ?? file.Path, out long owner, out _))
                return new Dictionary<string, PrimaryDirectoryMetadata>();
            var chain = new List<PrimaryDirectoryMetadata>();
            var seen = new HashSet<long>();
            while (index.Directories.TryGetValue(owner, out var metadata) && seen.Add(owner) &&
                   index.CompleteDirectories.Contains(owner) && !index.ConflictingDirectories.Contains(owner))
            {
                chain.Add(metadata);
                long parent = index.Parents[owner];
                if (parent == owner) break;
                owner = parent;
            }
            chain.Reverse();
            if (chain.Count != source.Length || chain[0].PrimaryPath != "/")
                return new Dictionary<string, PrimaryDirectoryMetadata>();
            string logical = "";
            for (int depth = 1; depth < chain.Count; depth++)
            {
                var metadata = chain[depth];
                string native = "/" + string.Join('/', primary.Take(depth));
                if (!StringComparer.OrdinalIgnoreCase.Equals(metadata.PrimaryPath, native))
                    return new Dictionary<string, PrimaryDirectoryMetadata>();
                logical += "/" + NormalizeJolietName(source[depth - 1], true, variation);
                if (bindings.TryGetValue(logical, out var old) && old.PrimaryExtentLba != metadata.PrimaryExtentLba)
                    return new Dictionary<string, PrimaryDirectoryMetadata>();
                bindings[logical] = metadata;
                witnessedExtents.Add(metadata.PrimaryExtentLba!.Value);
            }
        }
        // Every physical member of a repeated alias must have an independent
        // ordinary-file anchor. Empty or shared-owner cases retain legacy fallbacks.
        if (index.Paths.Values.Where(v => v.Count > 1).Any(v => v.Any(e => !witnessedExtents.Contains(e))))
            bindings.Clear();
        return bindings;
    }
}
