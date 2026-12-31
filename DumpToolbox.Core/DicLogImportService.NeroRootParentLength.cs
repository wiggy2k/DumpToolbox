namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static long? SelectLoggedNeroRootParentLength(string application, long? loggedLength, bool useLoggedTemplate = false)
        // Nero's one-sector root-parent template can survive root expansion.
        // Large logged templates use the ordinary generated parent size instead.
        => loggedLength is > 0 and <= 8388608 && loggedLength % 2048 == 0 &&
           (useLoggedTemplate || application.TrimStart().StartsWith("NERO", StringComparison.OrdinalIgnoreCase) && loggedLength == 2048)
            ? loggedLength : null;
}
