using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    public const string EquivalentDicPayloadMatchMethod = "DIC equivalent source payloads; Joliet identity unresolved";

    // Timestamps and neighbouring extent order can suggest a payload, but cannot
    // distinguish long names when an intrinsic alias competitor has the same bytes.
    internal static void RecheckWeakEquivalentDicIdentities(Dictionary<string, SkeletonSourceMatch> matches,
        FileInfo[] files, IReadOnlyDictionary<string, string> relativePaths, CancellationToken token)
    {
        foreach (string key in matches.Keys.ToArray())
        {
            var match = matches[key];
            if (match.IsXa || match.SourceImageLba is not null || match.SourceRelativePath is null ||
                match.Entry.DataLength is <= 0 or > 1024 * 1024 || match.MatchMethod is not
                ("DICSimulator PROVEN_PARENT_RESCAN_SIZE_TIMESTAMP" or
                 "DICSimulator PROVEN_PARENT_STRICT_ALIAS_SIZE_TIMESTAMP" or
                 "DICSimulator RESIDUAL_MUTUAL_UNIQUE_SIZE_TIMESTAMP" or
                 "Same-directory exact size + unique DIC recording timestamp" or
                 "Same-directory exact size + DIC-proven local extent/name bracket" or
                 "Same-directory exact size + DIC-proven ordinal Joliet extent order")) continue;
            string primary = GetDicFilename(NormalizeDicRelativePath(match.Entry.IsoOriginalPath ?? match.Entry.Path));
            if (primary.Equals(Path.GetFileName(match.SourcePath), StringComparison.OrdinalIgnoreCase)) continue;
            string parent = GetDicParentPath(NormalizeDicRelativePath(match.SourceRelativePath));
            // Inspect the complete preclaim family. Other weak assignments must
            // not remove competitors or manufacture a unique pathname.
            var competitors = files.Where(file => file.Length == match.Entry.DataLength &&
                !GetPathComparer().Equals(file.FullName, Path.GetFullPath(match.SourcePath)) &&
                relativePaths.TryGetValue(file.FullName, out string? relative) &&
                GetDicParentPath(NormalizeDicRelativePath(relative)).Equals(parent, StringComparison.OrdinalIgnoreCase) &&
                (DicLogImportService.SourceJolietPathMatchesPrimaryEntry("/" + file.Name, "/" + primary) ||
                 DonorJolietPathMatchesIsoCollisionAlias(file.Name, primary, allowFirstMember: true))).Take(129).ToArray();
            if (competitors.Length > 128) continue;
            foreach (var competitor in competitors)
            {
                token.ThrowIfCancellationRequested();
                if (!DicSourceFilesHaveIdenticalPayloads(match.SourcePath, competitor.FullName, token)) continue;
                matches[key] = match with { SourceRelativePath = null, MatchMethod = EquivalentDicPayloadMatchMethod };
                break;
            }
        }
    }

    internal static void MatchEquivalentDicPayloads(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, IReadOnlyDictionary<string, string> provenParents,
        CancellationToken token)
    {
        foreach (var entry in inspection.Entries.Where(e => e.RequiresSource && !matches.ContainsKey(e.Path) &&
                     e.CanRestore && e.SpecialKind == SkeletonSpecialKind.None && !e.ContainsMode2Form2 &&
                     (e.IsoFileFlags & 0x84) == 0 && e.DataLength > 0))
        {
            token.ThrowIfCancellationRequested();
            string primary = NormalizeDicRelativePath(entry.IsoOriginalPath ?? entry.Path);
            string primaryParent = GetDicParentPath(primary);
            string[] parents;
            if (provenParents.TryGetValue(primaryParent, out string? parent)) parents = [parent];
            else
            {
                parents = relativePaths.Values.Select(GetDicParentPath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(p => EquivalentPayloadParentCompatible(p, primaryParent)).ToArray();
            }
            // Rock Ridge relocates deep directories into its standard RR_MOVED
            // container, while a visible source tree retains the original depth.
            // Only recover bytes when every matching leaf/size candidate agrees;
            // this does not establish the supplementary directory identity.
            bool relocated = primary.Split('/')[0].Equals(".RR_MOVED", StringComparison.OrdinalIgnoreCase) ||
                             primary.Split('/')[0].Equals("RR_MOVED", StringComparison.OrdinalIgnoreCase);
            if (parents.Length == 0 && !relocated) continue;
            var compatible = files.Where(f => f.Length == entry.DataLength && relativePaths.TryGetValue(f.FullName, out var relative) &&
                (parents.Contains(GetDicParentPath(relative), StringComparer.OrdinalIgnoreCase) || relocated) &&
                (DicLogImportService.SourceJolietPathMatchesPrimaryEntry("/" + GetDicFilename(relative), "/" + GetDicFilename(primary)) ||
                 relocated && GetDicFilename(relative).TrimEnd('.').Equals(GetDicFilename(primary).TrimEnd('.'), StringComparison.OrdinalIgnoreCase) ||
                 DonorJolietPathMatchesIsoCollisionAlias(GetDicFilename(relative), GetDicFilename(primary), allowFirstMember: true) ||
                 OpaqueHashedPayloadLeafCompatible(GetDicFilename(relative), GetDicFilename(primary)) &&
                    entry.RecordingTime is DateTimeOffset timestamp && SourceTimestampMatchesDicRecordingTime(f, timestamp))).ToArray();
            if (compatible.Length < 2) continue;
            bool equal = true;
            foreach (var source in compatible.Skip(1))
            {
                token.ThrowIfCancellationRequested();
                if (!DicSourceFilesHaveIdenticalPayloads(compatible[0].FullName, source.FullName, token)) { equal = false; break; }
            }
            if (!equal) continue;
            // This proves bytes only. Do not attach an arbitrary long filename;
            // the whole-image candidate search must establish that separately.
            using var payload = File.OpenRead(compatible[0].FullName);
            matches[entry.Path] = new(entry, compatible[0].FullName,
                Convert.ToHexString(SHA1.HashData(payload)).ToLowerInvariant(), false, EquivalentDicPayloadMatchMethod);
        }
    }

    private static bool EquivalentPayloadParentCompatible(string source, string primary)
    {
        var left = NormalizeDicRelativePath(source).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var right = NormalizeDicRelativePath(primary).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (left.Length != right.Length) return false;
        for (int n = 0; n < left.Length; n++)
        {
            if (JolietComponentProjectsToIsoComponent(left[n], right[n], false)) continue;
            string projection = JolietNameProjection.ToIsoLevel1(JolietNameProjection.ElidePunctuation(left[n], false), false);
            if (!DonorJolietPathMatchesIsoCollisionAlias(projection, right[n], allowFirstMember: true)) return false;
        }
        return true;
    }

    internal static bool OpaqueHashedPayloadLeafCompatible(string source, string primary)
    {
        int dot = primary.LastIndexOf('.');
        string stem = dot < 0 ? primary : primary[..dot];
        var match = Regex.Match(stem, @"^(?<prefix>[A-Z0-9_]{1,2})[0-9A-F]{4}~1$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return false;
        string generated = WindowsHashed83Leaf(source);
        int sourceDot = generated.LastIndexOf('.');
        string extension = dot < 0 ? "" : primary[dot..], sourceExtension = sourceDot < 0 ? "" : generated[sourceDot..];
        return generated.StartsWith(match.Groups["prefix"].Value, StringComparison.OrdinalIgnoreCase) &&
            extension.Equals(sourceExtension, StringComparison.OrdinalIgnoreCase);
    }
}

