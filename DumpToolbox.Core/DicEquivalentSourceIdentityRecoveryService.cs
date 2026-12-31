using System.Security.Cryptography;

namespace DumpToolbox.Core;

/// <summary>Checks bounded visible identities for payload-equivalent ordinary files.</summary>
public sealed partial class DicEquivalentSourceIdentityRecoveryService
{
    private const string RetainedPathMethod = "Generic hash-trial naming candidate: retained ordinary payload source";

    internal static Dictionary<string, SkeletonSourceMatch>? BuildRetainedPathPlan(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sources, CancellationToken token)
    {
        var uncertain = matches.Where(p => p.Value.MatchMethod == SkeletonResurrectionService.EquivalentDicPayloadMatchMethod).ToArray();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || uncertain.Length is 0 or > 64 ||
            !Directory.Exists(sources) || inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;
        string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        for (var directory = new DirectoryInfo(Path.GetFullPath(sources)); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        var plan = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in uncertain)
        {
            token.ThrowIfCancellationRequested(); var match = pair.Value;
            if (match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                match.GeneratedPayload is not null || match.CatalogueSource is not null || match.SourceZeroPaddingBytes != 0 ||
                match.Entry.IsSpecial || match.Entry.DataLength <= 0 || match.Entry.ContainsMode2Form2 ||
                match.Entry.Extents is { Count: > 1 } || (match.Entry.IsoFileFlags & 0x84) != 0 ||
                !File.Exists(match.SourcePath) || (File.GetAttributes(match.SourcePath) & FileAttributes.ReparsePoint) != 0 ||
                !Path.GetFullPath(match.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(match.SourcePath).Length != match.Entry.DataLength) return null;
            for (var directory = new FileInfo(match.SourcePath).Directory; directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            string relative = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sources, match.SourcePath));
            if (string.IsNullOrWhiteSpace(relative) || relative.Replace('\\', '/').Split('/').Any(part => part is "." or "..")) return null;
            plan[pair.Key] = match with { SourceRelativePath = relative, MatchMethod = RetainedPathMethod };
        }
        // Equal payloads can legitimately share byte-source evidence. Such a
        // repeated path does not establish distinct visible identities.
        var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in plan.Values.Where(m => !m.Entry.IsSpecial && m.SourceImageLba is null &&
                     m.GeneratedPayload is null && m.CatalogueSource is null && !string.IsNullOrWhiteSpace(m.SourcePath) && File.Exists(m.SourcePath)))
            if (!owners.Add(Path.GetFullPath(match.SourcePath))) return null;
        return plan;
    }

    internal static bool AliasAncestryMatches(string native, string visible)
    {
        var a = native.Replace('\\', '/').Trim('/').Split('/');
        var b = visible.Replace('\\', '/').Trim('/').Split('/');
        if (a.Length != b.Length) return false;
        for (int n = 0; n < a.Length; n++)
        {
            int tilde = a[n].IndexOf('~');
            if (tilde < 1)
            {
                if (!a[n].Equals(b[n], StringComparison.OrdinalIgnoreCase)) return false;
                continue;
            }
            string stem = Path.GetFileNameWithoutExtension(a[n]);
            if (tilde >= stem.Length - 1 || !stem[(tilde + 1)..].All(char.IsAsciiDigit) ||
                !Path.GetFileNameWithoutExtension(b[n]).StartsWith(a[n][..tilde], StringComparison.OrdinalIgnoreCase) ||
                !Path.GetExtension(b[n]).TrimStart('.').StartsWith(Path.GetExtension(a[n]).TrimStart('.'), StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    internal static IReadOnlyList<Dictionary<string, SkeletonSourceMatch>> BuildPlans(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sources, CancellationToken token)
    {
        var uncertain = matches.Where(p => p.Value.MatchMethod == SkeletonResurrectionService.EquivalentDicPayloadMatchMethod).ToArray();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || uncertain.Length is 0 or > 16 ||
            !Directory.Exists(sources) || inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return [];
        string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fixedOwners = matches.Where(p => p.Value.MatchMethod != SkeletonResurrectionService.EquivalentDicPayloadMatchMethod &&
            !string.IsNullOrWhiteSpace(p.Value.SourceRelativePath)).Select(p => Path.GetFullPath(p.Value.SourcePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordinary = Directory.EnumerateFiles(sources, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
            .Where(p => !fixedOwners.Contains(Path.GetFullPath(p))).ToArray();
        var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        byte[] Hash(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!hashes.TryGetValue(path, out var value))
            {
                using var input = File.OpenRead(path);
                value = SHA256.HashData(input); hashes[path] = value;
            }
            return value;
        }
        var options = new List<(string Key, SkeletonSourceMatch Match, string[] Files)>();
        foreach (var pair in uncertain)
        {
            token.ThrowIfCancellationRequested(); var m = pair.Value;
            if (m.IsXa || m.SourceImageLba is not null || m.SourceImageExtents is { Count: > 0 } ||
                m.GeneratedPayload is not null || !File.Exists(m.SourcePath) ||
                !Path.GetFullPath(m.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(m.SourcePath).Length != m.Entry.DataLength) return [];
            byte[] expected = Hash(m.SourcePath);
            var files = ordinary.Where(p => new FileInfo(p).Length == m.Entry.DataLength &&
                AliasAncestryMatches(m.Entry.IsoOriginalPath ?? m.Entry.Path, Path.GetRelativePath(sources, p)))
                .Where(p => Hash(p).AsSpan().SequenceEqual(expected)).Order(StringComparer.Ordinal).ToArray();
            if (files.Length is 0 or > 8) return [];
            options.Add((pair.Key, m, files));
        }
        var plans = new List<Dictionary<string, SkeletonSourceMatch>>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selected = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
        void Walk(int at)
        {
            token.ThrowIfCancellationRequested(); if (plans.Count > 32) return;
            if (at == options.Count) { plans.Add(new(selected, StringComparer.OrdinalIgnoreCase)); return; }
            var option = options[at];
            foreach (string file in option.Files)
            {
                if (!used.Add(file)) continue;
                selected[option.Key] = option.Match with { SourcePath = file,
                    SourceRelativePath = Path.GetRelativePath(sources, file),
                    MatchMethod = "Generic hash-trial naming candidate: ancestry-consistent equivalent payload" };
                Walk(at + 1); used.Remove(file);
            }
        }
        Walk(0); return plans.Count <= 32 ? plans : [];
    }

    public async Task<DicAmbiguousSourceRecoveryResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        var retainedPlan = BuildRetainedPathPlan(inspection, matches, sources, cancellationToken);
        int forwardPlanCount = 0;
        bool SamePlan(Dictionary<string, SkeletonSourceMatch> plan, Dictionary<string, SkeletonSourceMatch> other)
            => plan.Count == other.Count && plan.All(p => other.TryGetValue(p.Key, out var prior) &&
                prior.SourceRelativePath == p.Value.SourceRelativePath && Path.GetFullPath(prior.SourcePath)
                    .Equals(Path.GetFullPath(p.Value.SourcePath), StringComparison.OrdinalIgnoreCase));
        IEnumerable<(Dictionary<string, SkeletonSourceMatch> Plan, string Kind)> Plans()
        {
            if (retainedPlan is not null) yield return (retainedPlan, "retained");
            var forwardPlans = BuildForwardProjectionPlans(inspection, matches, sources, cancellationToken);
            forwardPlanCount = forwardPlans.Count;
            foreach (var plan in forwardPlans)
                if (retainedPlan is null || !SamePlan(plan, retainedPlan)) yield return (plan, "forward");
            // Literal ancestry plans retain their existing broader recovery even
            // if a forward plan failed the smaller names/XA/padding check.
            foreach (var plan in BuildPlans(inspection, matches, sources, cancellationToken))
                if (retainedPlan is null || !SamePlan(plan, retainedPlan)) yield return (plan, "ancestry");
        }
        long length = checked(inspection.SectorCount * inspection.SectorSize);
        string original = inspection.MaterializedSkeletonPath ?? inspection.SkeletonPath;
        if (!File.Exists(original) || new FileInfo(original).Length != length) return null;
        string prefix = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(original))!, ".dic-equivalent-" + Guid.NewGuid().ToString("N"));
        string skeleton = prefix + ".skeleton", trial = prefix + ".candidate";
        bool retained = false;
        try
        {
            foreach (var (plan, kind) in Plans())
            {
                bool bounded = kind != "ancestry";
                progress?.Report(kind == "retained"
                    ? "DIC EQUIVALENT IDENTITIES: Checking one retained ordinary-source naming hypothesis before bounded alias assignments; every supplied target hash is required."
                    : kind == "forward" ? "DIC EQUIVALENT IDENTITIES: Checking a complete forward-projection assignment with consistent parent identities; every supplied target hash is required."
                    : "DIC EQUIVALENT IDENTITIES: Checking a complete ancestry-consistent source assignment; every supplied target hash is required.");
                cancellationToken.ThrowIfCancellationRequested(); File.Copy(original, skeleton, true);
                var candidateInspection = inspection with { SkeletonPath = skeleton, MaterializedSkeletonPath = null };
                var update = await new DicLogImportService().ApplyMatchedJolietNamesAsync(candidateInspection,
                    plan, sources, true, cancellationToken);
                if (!update.Updated || update.Warnings.Any(w => w.Contains("trustworthy Joliet pathname", StringComparison.Ordinal))) continue;
                var restored = await new SkeletonResurrectionService().ResurrectAsync(candidateInspection,
                    plan, trial, false, cancellationToken: cancellationToken);
                var hashes = await new HashCalculationService().CalculateAsync(trial, new(), cancellationToken: cancellationToken);
                if (!Matches(hashes) && bounded)
                {
                    // Keep this first hypothesis bounded: the existing writer-
                    // selected padding model can accompany reconstructed names
                    // without launching unrelated metadata/EOF iterations.
                    var padding = await new DicJolietIdentifierPaddingRecoveryService().TryRecoverAsync(
                        candidateInspection, trial, hashes, progress, cancellationToken);
                    if (padding is not null) hashes = padding;
                }
                if (!Matches(hashes) && bounded)
                {
                    var prefixXa = await new DicUniformJolietXaRecoveryService().TryRecoverRootPrefixAsync(
                        candidateInspection, trial, hashes, progress, cancellationToken, []);
                    if (prefixXa is not null) hashes = prefixXa;
                }
                // A very small complete forward family can require a separate
                // supported layout rule too. Keep the broader assignment family
                // on its existing inexpensive checks rather than multiplying work.
                bool sharedForward = kind == "forward" && forwardPlanCount is 1 or 2;
                if (!Matches(hashes) && (!bounded || sharedForward))
                {
                    if (sharedForward)
                        progress?.Report("DIC EQUIVALENT IDENTITIES: At most two complete forward assignments remain; testing the shared DIC recovery stages with this source-derived plan.");
                    await new DicRebuildRecoveryService().TryRecoverAsync(candidateInspection, restored, plan, sources,
                        update, true, hashes, progress, cancellationToken: cancellationToken);
                    hashes = await new HashCalculationService().CalculateAsync(trial, new(), cancellationToken: cancellationToken);
                }
                if (!Matches(hashes)) continue;
                var verified = plan.ToDictionary(p => p.Key, p => p.Value.MatchMethod == RetainedPathMethod || p.Value.MatchMethod == ForwardProjectionMethod ||
                    p.Value.MatchMethod.StartsWith("Generic hash-trial naming candidate: ancestry-consistent", StringComparison.Ordinal)
                    ? p.Value with { MatchMethod = "DIC whole-image hash-verified ambiguous source" } : p.Value, StringComparer.OrdinalIgnoreCase);
                retained = true;
                progress?.Report("DIC EQUIVALENT IDENTITIES: Complete source identities and shared app recovery match size and every supplied target hash.");
                return new(trial, verified, update);
            }
            return null;
        }
        finally
        {
            if (File.Exists(skeleton)) File.Delete(skeleton);
            if (!retained && File.Exists(trial)) File.Delete(trial);
        }
        bool Matches(HashCalculationResult hashes)
        {
            bool Check(string name, string? value) => string.IsNullOrWhiteSpace(value) ||
                hashes.Hashes.TryGetValue(name, out var actual) && actual.Equals(value, StringComparison.OrdinalIgnoreCase);
            return hashes.FileLength == length && Check("CRC32", inspection.ExpectedImageCrc32) &&
                Check("MD5", inspection.ExpectedImageMd5) && Check("SHA-1", inspection.ExpectedImageSha1);
        }
    }
}
