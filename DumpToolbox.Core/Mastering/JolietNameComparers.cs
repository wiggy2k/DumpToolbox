using System.Globalization;
using System.Text;

namespace DumpToolbox.Core.Mastering;

/// <summary>
/// Formatter-specific Joliet identifier comparers kept outside the generic directory writer.
/// </summary>
public static class JolietNameComparers
{
    // Compare stems ordinally; equal stems retain the logged primary order via
    // OrderRecords' existing tie breaker. Do not infer an extension tie policy.
    public static IComparer<string> CaseSensitiveFilenameStemIdentifier { get; } = Comparer<string>.Create((left, right) =>
    {
        if (left is null || right is null) return StringComparer.Ordinal.Compare(left, right);
        static ReadOnlySpan<char> Stem(string value)
        {
            var text = value.AsSpan();
            int version = text.LastIndexOf(';');
            if (version >= 0 && version + 1 < text.Length &&
                text[(version + 1)..].IndexOfAnyExceptInRange('0', '9') < 0)
                text = text[..version];
            int dot = text.LastIndexOf('.');
            return dot > 0 ? text[..dot] : text;
        }
        return Stem(left).SequenceCompareTo(Stem(right));
    });
    internal sealed class NativeDirectoryRecordOrderComparer : IComparer<string>
    {
        public int Compare(string? left, string? right) => 0;
    }
    internal static IComparer<string> NativeDirectoryRecordOrder { get; } = new NativeDirectoryRecordOrderComparer();
    public static IComparer<string> ShiftJisByteOrder { get; } = Comparer<string>.Create((left, right) =>
    {
        if (left is null || right is null) return StringComparer.Ordinal.Compare(left, right);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        byte[]? Encode(string value)
        {
            try { return encoding.GetBytes(value); }
            catch (EncoderFallbackException) { return null; }
        }
        var a = Encode(left); var b = Encode(right);
        // Deterministic order for explicit candidate APIs; automatic selection
        // rejects any unrepresentable names before using this comparer.
        if (a is null || b is null)
            return a is null && b is null ? StringComparer.Ordinal.Compare(left, right) : a is null ? 1 : -1;
        return a.AsSpan().SequenceCompareTo(b);
    });
    public static IComparer<string> CaseInsensitiveShiftJisByteOrder { get; } = Comparer<string>.Create((left, right) =>
        ShiftJisByteOrder.Compare(left?.ToUpperInvariant()!, right?.ToUpperInvariant()!));
    // Lowercase folding orders punctuation differently from OrdinalIgnoreCase's
    // uppercase folding, while retaining the original spelling in the image.
    public static IComparer<string> LowercaseFoldedUcs2Identifier { get; } = Comparer<string>.Create((left, right) =>
        StringComparer.Ordinal.Compare(left?.ToLowerInvariant(), right?.ToLowerInvariant()));
    internal sealed class DirectoriesFirstIdentifierComparer : IComparer<string>
    {
        public int Compare(string? left, string? right) => LowercaseFoldedUcs2Identifier.Compare(left!, right!);
    }
    public static IComparer<string> DirectoriesFirstLowercaseFoldedUcs2Identifier { get; } = new DirectoriesFirstIdentifierComparer();
    public static IComparer<string> LittleEndianUcs2ByteOrder { get; } = Comparer<string>.Create((left, right) =>
    {
        if (left is null || right is null) return StringComparer.Ordinal.Compare(left, right);
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            int low = (left[i] & 255).CompareTo(right[i] & 255);
            if (low != 0) return low;
            int high = (left[i] >> 8).CompareTo(right[i] >> 8);
            if (high != 0) return high;
        }
        return left.Length.CompareTo(right.Length);
    });
    public static IComparer<string> AccentFoldedCaseSensitive { get; } = new AccentFoldedComparer();
    public static IComparer<string> CompatibilityCaseInsensitive { get; } = Comparer<string>.Create((left, right) =>
        StringComparer.OrdinalIgnoreCase.Compare(left?.Normalize(NormalizationForm.FormKC), right?.Normalize(NormalizationForm.FormKC)));
    public static IComparer<string> CompatibilityFilenameCaseInsensitive { get; } = Comparer<string>.Create((left, right) =>
    {
        if (left is null || right is null) return StringComparer.OrdinalIgnoreCase.Compare(left, right);
        left = left.Normalize(NormalizationForm.FormKC); right = right.Normalize(NormalizationForm.FormKC);
        int leftDot = left.LastIndexOf('.'), rightDot = right.LastIndexOf('.');
        string leftStem = leftDot > 0 ? left[..leftDot] : left, rightStem = rightDot > 0 ? right[..rightDot] : right;
        int stem = StringComparer.OrdinalIgnoreCase.Compare(leftStem, rightStem);
        return stem != 0 ? stem : StringComparer.OrdinalIgnoreCase.Compare(leftDot > 0 ? left[(leftDot + 1)..] : "", rightDot > 0 ? right[(rightDot + 1)..] : "");
    });

    private sealed class AccentFoldedComparer : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            string foldedX = FoldDiacritics(x);
            string foldedY = FoldDiacritics(y);
            int baseCompare = StringComparer.Ordinal.Compare(foldedX, foldedY);
            return baseCompare != 0 ? baseCompare : StringComparer.Ordinal.Compare(x, y);
        }
    }

    private static string FoldDiacritics(string value)
    {
        string normalized = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (char ch in normalized)
        {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                continue;
            builder.Append(ch);
        }
        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}
