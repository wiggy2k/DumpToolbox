using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Bounded ordinary-file recovery for duplicate native ISO aliases, accepted only by whole-image hashes.</summary>
public sealed class DicDuplicateRecordSourceRecoveryService
{
    private sealed record Plan(SkeletonDonorRequirement[] Records, string[][] Sources);

    public static bool CanAttempt(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory)
    {
        try { return Prepare(inspection, matches, sourceDirectory, default) is { } plan && BuildAssignments(plan, default).Count > 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static Plan? Prepare(SkeletonInspectionResult i, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sources, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (i.SourceKind != SkeletonSourceKind.DiscImageCreator || i.ImageKind != SkeletonImageKind.Raw2352 ||
            i.SectorSize != 2352 || i.BaseLba != 0 || i.SectorCount is <= 0 or > 450_000 ||
            i.DicHfsPartitions is { Count: > 0 } || !Directory.Exists(sources) ||
            !uint.TryParse(i.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(i.ExpectedImageMd5) && string.IsNullOrWhiteSpace(i.ExpectedImageSha1) ||
            i.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;
        var records = (i.DonorRequirements ?? []).Where(d => d.BlocksResurrection).ToArray();
        if (records.Length is < 2 or > 8 || records.Any(d => d.Reason != "duplicate non-associated ISO pathname" ||
            d.DataLength <= 0 || d.ExtendedAttributeRecordLength != 0 || d.FileUnitSize != 0 || d.InterleaveGapSize != 0 ||
            d.ContainsMode2Form2 || (d.FileFlags & 0x86) != 0 ||
            d.PhysicalSectorCount > 0 && d.PhysicalSectorCount != (d.DataLength + 2047) / 2048 ||
            d.ExtentLba + (d.DataLength + 2047) / 2048 > i.SectorCount)) return null;
        var ranges = records.OrderBy(d => d.ExtentLba).ToArray();
        if (ranges.Zip(ranges.Skip(1), (a, b) => a.ExtentLba + (a.DataLength + 2047) / 2048 > b.ExtentLba).Any(x => x)) return null;

        string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in matches.Values.Where(m => !m.Entry.IsSpecial && !m.Entry.IsEmpty))
        {
            if (m.IsXa || m.SourceImageLba is not null || m.SourceImageExtents is { Count: > 0 } ||
                m.GeneratedPayload is not null || m.CatalogueSource is not null || m.SourceZeroPaddingBytes != 0 ||
                !File.Exists(m.SourcePath) || !Path.GetFullPath(m.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(m.SourcePath).Length != m.Entry.DataLength) return null;
            owners.Add(Path.GetFullPath(m.SourcePath));
        }
        for (var directory = new DirectoryInfo(Path.GetFullPath(sources)); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        var unused = Directory.EnumerateFiles(sources, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
            .Where(p => !owners.Contains(Path.GetFullPath(p)) && Path.GetFileName(p) != ".dumptoolbox_iso_manifest.json")
            .Take(65).Select(p => new FileInfo(p)).ToArray();
        if (unused.Length > 64) return null;
        var options = new List<string[]>(); long combinations = 1;
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            var candidates = unused.Where(f => f.Length == record.DataLength && DicLogImportService.SourceJolietPathMatchesPrimaryEntry(
                    DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sources, f.FullName)), record.Path))
                .Select(f => f.FullName).Order(StringComparer.Ordinal).Take(9).ToArray();
            if (candidates.Length is 0 or > 8 || (combinations *= candidates.Length) > 16) return null;
            options.Add(candidates);
        }
        return new(records, options.ToArray());
    }

    private static IReadOnlyList<string[]> BuildAssignments(Plan plan, CancellationToken token)
    {
        var assignments = new List<string[]>(); var chosen = new string[plan.Records.Length];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(int n)
        {
            token.ThrowIfCancellationRequested();
            if (n == chosen.Length) { assignments.Add(chosen.ToArray()); return; }
            foreach (string path in plan.Sources[n])
                if (used.Add(path)) { chosen[n] = path; Walk(n + 1); used.Remove(path); }
        }
        Walk(0); return assignments;
    }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var plan = Prepare(inspection, matches, sourceDirectory, cancellationToken);
        if (plan is null || baseline.FileLength != inspection.SectorCount * 2352 ||
            !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !File.Exists(inspection.EffectiveSkeletonPath) || new FileInfo(inspection.EffectiveSkeletonPath).Length != baseline.FileLength) return null;
        var assignments = BuildAssignments(plan, cancellationToken);
        if (assignments.Count == 0) return null;
        string parent = Path.GetDirectoryName(Path.GetFullPath(imagePath))!;
        string scratch = Path.Combine(parent, ".dic-duplicate-records-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (string[] assignment in assignments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var holds = new List<FileStream>();
                try
                {
                    for (int n = 0; n < assignment.Length; n++)
                    {
                        var hold = new FileStream(assignment[n], FileMode.Open, FileAccess.Read, FileShare.Read);
                        holds.Add(hold); if (hold.Length != plan.Records[n].DataLength) return null;
                    }
                    string skeleton = Path.Combine(scratch, "native.skeleton"), candidate = Path.Combine(scratch, "candidate.bin");
                    File.Copy(inspection.EffectiveSkeletonPath, skeleton, true);
                    var entries = inspection.Entries.ToList();
                    var sources = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
                    var keys = entries.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    for (int n = 0; n < plan.Records.Length; n++)
                    {
                        var d = plan.Records[n]; string key = d.Path;
                        // This is an internal record identity, not a logged long
                        // filename or a native version number. Alias normalization
                        // strips the numeric qualifier before metadata synthesis.
                        if (!keys.Add(key)) { key += ";" + d.ExtentLba; if (!keys.Add(key)) return null; }
                        var entry = new SkeletonContentEntry(key, d.ExtentLba, d.DataLength, null, null,
                            RequiresSource: true, PhysicalSectorCount: (d.DataLength + 2047) / 2048,
                            PathAliases: [d.Path], IsoOriginalPath: d.Path, IsoFileFlags: d.FileFlags);
                        entries.Add(entry);
                        sources[key] = new(entry, assignment[n], "", false,
                            "Joliet path -> native duplicate ISO9660 record + exact size (hash candidate)",
                            DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, assignment[n])));
                    }
                    var augmented = inspection with { SkeletonPath = skeleton, MaterializedSkeletonPath = null, Entries = entries,
                        DonorRequirements = (inspection.DonorRequirements ?? []).Except(plan.Records).ToArray() };
                    progress?.Report($"DIC DUPLICATE RECORDS: Testing {plan.Records.Length} native records from distinct ordinary sources; every supplied target hash is required.");
                    await new DicLogImportService().ApplyMatchedJolietNamesAsync(augmented, sources, sourceDirectory, false,
                        cancellationToken: cancellationToken);
                    var rebuilt = await new SkeletonResurrectionService().ResurrectAsync(augmented, sources, candidate, false,
                        cancellationToken: cancellationToken);
                    if (rebuilt.MissingEntries != 0) continue;
                    var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                    bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) ||
                        actual.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
                    if (actual.FileLength != inspection.SectorCount * 2352 || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                        !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                    cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
                    progress?.Report("DIC DUPLICATE RECORDS: Ordinary payloads and record-qualified native metadata match the size and every supplied target hash.");
                    return actual with { FilePath = imagePath };
                }
                finally { foreach (var hold in holds) hold.Dispose(); }
            }
            return null;
        }
        finally
        {
            string expected = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(scratch).StartsWith(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Duplicate-record cleanup escaped its output directory");
            if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
        }
    }
}
