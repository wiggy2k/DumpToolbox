using System.Globalization;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static IReadOnlyDictionary<string, string> MapCompleteEmptyDirectoryNames(
        IReadOnlyList<string> nativeNames, IReadOnlyList<string> sourceNames)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (nativeNames.Count is 0 or > 64 || nativeNames.Count != sourceNames.Count ||
            nativeNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != nativeNames.Count ||
            sourceNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != sourceNames.Count) return result;
        // One missing child in a mapped native parent and one retained empty
        // source child establish a residual identity without guessing its alias.
        if (nativeNames.Count == 1) { result[nativeNames[0]] = sourceNames[0]; return result; }
        var byNumber = new Dictionary<int, string>(); string? commonStem = null;
        foreach (string name in sourceNames)
        {
            Match suffix = Regex.Match(name, @"^(?<stem>.+?)(?<number>[0-9]+)$", RegexOptions.CultureInvariant);
            string stem = suffix.Groups["stem"].Value.TrimEnd('_', '-', ' ').ToUpperInvariant();
            if (!suffix.Success || stem.Length == 0 || stem.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
                !int.TryParse(suffix.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                !byNumber.TryAdd(number, name) || commonStem is not null && commonStem != stem) return new Dictionary<string, string>();
            commonStem = stem;
        }
        if (commonStem is null) return result;
        int first = byNumber.Keys.Min();
        if (!byNumber.Keys.Order().Select((n, index) => (long)n == (long)first + index).All(same => same)) return new Dictionary<string, string>();
        var seen = new HashSet<int>();
        foreach (string native in nativeNames)
        {
            Match suffix = Regex.Match(native, @"^(?<stem>.+?)(?<number>[0-9]+)$", RegexOptions.CultureInvariant);
            if (!suffix.Success || native.Length > 8 ||
                !int.TryParse(suffix.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                !seen.Add(number) || !byNumber.TryGetValue(number, out string? source)) return new Dictionary<string, string>();
            string digits = number.ToString(CultureInfo.InvariantCulture); int width = 8 - digits.Length;
            if (width <= 0 || !native.Equals(commonStem[..Math.Min(width, commonStem.Length)] + digits, StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, string>();
            result[native] = source;
        }
        return result;
    }

    // Only missing native directory nodes consume these candidates. Populated
    // source folders already belong to the file-derived tree, even when their
    // native names are collision aliases rather than literal spellings.
    internal static IReadOnlyList<string> ReadRetainedEmptyDirectoryPaths(string sourceDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(sourceDirectory)) return [];
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return [];
        var options = new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var populated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(root, "*", options))
        {
            token.ThrowIfCancellationRequested();
            for (var directory = new FileInfo(file).Directory; directory is not null &&
                 !directory.FullName.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                 directory.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase); directory = directory.Parent)
                populated.Add(directory.FullName);
        }
        var result = new List<string>();
        foreach (string directory in Directory.EnumerateDirectories(root, "*", options))
        {
            token.ThrowIfCancellationRequested();
            if (!populated.Contains(Path.GetFullPath(directory)))
                result.Add(NormalizeIsoPath(DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, directory))));
        }
        return result.Order(StringComparer.Ordinal).ToArray();
    }
}
