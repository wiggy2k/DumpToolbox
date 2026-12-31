using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    // An earlier size/path match must not hide an independently exact NT checksum
    // identity. Revalidate the complete preclaim family; never change assignments.
    internal static void RevalidateWindowsHashedDicIdentities(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, FileInfo[] files,
        IReadOnlyDictionary<string, string> relativePaths, string sourceDirectory, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator) return;
        string root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Ordinary(FileInfo file)
        {
            if (!file.Exists || !file.FullName.StartsWith(root, comparison)) return false;
            for (FileSystemInfo? node = file; node is not null;
                 node = node is FileInfo f ? f.Directory : ((DirectoryInfo)node).Parent)
                if ((node.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        foreach (var entry in inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0 && (e.IsoFileFlags & 6) == 0))
        {
            token.ThrowIfCancellationRequested();
            if (!matches.TryGetValue(entry.Path, out var match) || match.IsXa || match.SourceImageLba is not null ||
                match.GeneratedPayload is not null || match.SourceImageExtents is { Count: > 0 } ||
                match.CatalogueSource is not null || match.SourceZeroPaddingBytes != 0 ||
                match.MatchMethod == "DICSimulator WINDOWS_NT_HASHED_83_EXACT") continue;
            string primary = NormalizeDicRelativePath(entry.IsoOriginalPath ?? entry.Path);
            string leaf = StripIsoVersionForMatching(GetDicFilename(primary));
            if (!Regex.IsMatch(leaf, @"^[A-Z0-9_]{2}[0-9A-F]{4}~1(?:\.[A-Z0-9_]{1,3})?$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
            var candidates = files.Where(f => Ordinary(f) && f.Length == entry.DataLength &&
                    (entry.RecordingTime is not DateTimeOffset stamp || SourceTimestampMatchesDicRecordingTime(f, stamp)) &&
                    relativePaths.TryGetValue(f.FullName, out var relative) &&
                    JolietParentProjectsToIsoParent(GetDicParentPath(relative), GetDicParentPath(primary)) &&
                    WindowsHashed83Leaf(GetDicFilename(relative)).Equals(leaf, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (candidates.Length != 1 || !GetPathComparer().Equals(candidates[0].FullName, Path.GetFullPath(match.SourcePath)) ||
                matches.Any(p => !p.Key.Equals(entry.Path, StringComparison.OrdinalIgnoreCase) &&
                    GetPathComparer().Equals(p.Value.SourcePath, match.SourcePath) && p.Value.Entry.ExtentLba != entry.ExtentLba)) continue;
            matches[entry.Path] = match with
            {
                MatchMethod = "DICSimulator WINDOWS_NT_HASHED_83_EXACT",
                SourceRelativePath = relativePaths[candidates[0].FullName]
            };
        }
    }
}
