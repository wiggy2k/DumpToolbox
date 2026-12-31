using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

internal static class JolietNameProjection
{
    internal static bool MatchesNumericShortAlias(string source, string target, bool isFile)
    {
        static string KeepShortNameCharacters(string part)
        {
            var builder = new StringBuilder(part.Length);
            foreach (char raw in part.Normalize(NormalizationForm.FormC))
            {
                char ch = char.ToUpperInvariant(raw);
                // Match the source matcher: numeric short aliases can retain
                // accented letters. Rechecking with ASCII-only rules loses an
                // already validated pathname when synthesizing Joliet records.
                if (char.IsLetterOrDigit(ch) || ch == '_')
                    builder.Append(ch);
            }
            return builder.ToString();
        }

        string sourceStem = source;
        string sourceExtension = string.Empty;
        string targetStem = target;
        string targetExtension = string.Empty;
        if (isFile)
        {
            int sourceDot = source.LastIndexOf('.');
            if (sourceDot > 0 && sourceDot < source.Length - 1)
            {
                sourceStem = source[..sourceDot];
                sourceExtension = source[(sourceDot + 1)..];
            }
            int targetDot = target.LastIndexOf('.');
            if (targetDot > 0 && targetDot < target.Length - 1)
            {
                targetStem = target[..targetDot];
                targetExtension = target[(targetDot + 1)..];
            }
        }

        // Accept _N and ~N collision suffixes subject to exact size, full path and reverse uniqueness checks.
        // Keep prefix punctuation aligned with IsIso83Character and reserve ~ for the delimiter.
        Match match = Regex.Match(
            targetStem,
            @"^(?<prefix>[\p{L}\p{Nd}_$%\-@!#&(){}^`']{1,6})(?:~|_)(?<n>[1-9][0-9]*)$",
            RegexOptions.IgnoreCase);
        if (!match.Success)
            return false;

        string normalizedSourceStem = KeepShortNameCharacters(sourceStem);
        string prefix = match.Groups["prefix"].Value.ToUpperInvariant();
        string comparableSourceStem = normalizedSourceStem.Replace("_", string.Empty, StringComparison.Ordinal);
        string comparablePrefix = KeepShortNameCharacters(prefix).Replace("_", string.Empty, StringComparison.Ordinal);
        if (comparablePrefix.Length == 0 ||
            comparableSourceStem.Length < comparablePrefix.Length ||
            !comparableSourceStem.StartsWith(comparablePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!isFile)
            return true;

        string normalizedSourceExtension = KeepShortNameCharacters(sourceExtension);
        string normalizedTargetExtension = KeepShortNameCharacters(targetExtension);
        if (normalizedTargetExtension.Length == 0)
            return normalizedSourceExtension.Length == 0;

        string expectedExtension = normalizedSourceExtension.Length <= 3
            ? normalizedSourceExtension
            : normalizedSourceExtension[..3];
        return expectedExtension.Equals(normalizedTargetExtension, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ToIsoLevel1(string value, bool isFile)
    {
        return ProjectJolietNameReplacingPunctuation(value, isFile, 8, 3);
    }

    // DIC reserves space for a file extension even when there is none.
    internal static string ToIsoLevel2(string value, bool isFile, bool reserveExtension = true)
        => ProjectJolietNameReplacingPunctuation(value, isFile, isFile ? 27 : 31, 3, reserveExtension);

    private static string ProjectJolietNameReplacingPunctuation(string value, bool isFile, int stemLimit, int extensionLimit, bool reserveExtension = true)
    {
        string stem = value;
        string extension = string.Empty;
        if (isFile)
        {
            int dot = value.LastIndexOf('.');
            if (dot > 0 && dot < value.Length - 1)
            {
                stem = value[..dot];
                extension = value[(dot + 1)..];
            }
        }

        static string NormalizePart(string part, int maxLength)
        {
            var builder = new StringBuilder(part.Length);
            foreach (char raw in part.Normalize(NormalizationForm.FormC))
            {
                char ch = char.ToUpperInvariant(raw);
                bool allowed = (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_';
                builder.Append(allowed ? ch : '_');
            }
            string result = builder.ToString();
            return result.Length <= maxLength ? result : result[..maxLength];
        }

        string projectedStem = NormalizePart(stem, !reserveExtension && extension.Length == 0 ? 31 : stemLimit);
        if (!isFile || extension.Length == 0)
            return projectedStem;
        string projectedExtension = NormalizePart(extension, extensionLimit);
        return projectedExtension.Length == 0 ? projectedStem : projectedStem + "." + projectedExtension;
    }

    internal static string ElidePunctuation(string value, bool isFile)
    {
        string stem = value;
        string extension = string.Empty;
        if (isFile)
        {
            int dot = value.LastIndexOf('.');
            if (dot > 0 && dot < value.Length - 1)
            {
                stem = value[..dot];
                extension = value[(dot + 1)..];
            }
        }

        static string KeepDCharacters(string part)
        {
            var builder = new StringBuilder(part.Length);
            foreach (char raw in part.Normalize(NormalizationForm.FormC))
            {
                char ch = char.ToUpperInvariant(raw);
                if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_')
                    builder.Append(ch);
            }
            return builder.ToString();
        }

        string projectedStem = KeepDCharacters(stem);
        if (!isFile || extension.Length == 0)
            return projectedStem;
        string projectedExtension = KeepDCharacters(extension);
        return projectedExtension.Length == 0 ? projectedStem : projectedStem + "." + projectedExtension;
    }

    internal static string RemoveSeparators(string value, bool isFile)
    {
        string stem = value;
        string extension = string.Empty;
        if (isFile)
        {
            int dot = value.LastIndexOf('.');
            if (dot > 0 && dot < value.Length - 1)
            {
                stem = value[..dot];
                extension = value[(dot + 1)..];
            }
        }

        static string KeepAlphaNumeric(string part)
        {
            var builder = new StringBuilder(part.Length);
            foreach (char raw in part.Normalize(NormalizationForm.FormC))
            {
                char ch = char.ToUpperInvariant(raw);
                if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
                    builder.Append(ch);
            }
            return builder.ToString();
        }

        string projectedStem = KeepAlphaNumeric(stem);
        if (!isFile || extension.Length == 0)
            return projectedStem;
        string projectedExtension = KeepAlphaNumeric(extension);
        return projectedExtension.Length == 0 ? projectedStem : projectedStem + "." + projectedExtension;
    }
}
