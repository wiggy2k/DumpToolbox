using System.Text;

namespace DumpToolbox.Core;

/// <summary>Reversible filenames for disc names Windows cannot represent.</summary>
internal static class DiscExtractionHostNames
{
    private const string Prefix = "__DIC_HOST_";
    private const string FileCollisionPrefix = "__DIC_FILE_";
    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
          "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    internal static bool RequiresEncoding(string name) => name.Length > 0 &&
        (name.EndsWith('.') || name.EndsWith(' ') || name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c)) ||
         Devices.Contains(name.Split('.')[0]));

    internal static string Encode(string name) => RequiresEncoding(name)
        ? Prefix + Convert.ToHexString(Encoding.UTF8.GetBytes(name)) : name;

    internal static string Decode(string name)
    {
        if (name.StartsWith(FileCollisionPrefix, StringComparison.Ordinal))
        {
            try
            {
                string original = new UTF8Encoding(false, true).GetString(Convert.FromHexString(name[FileCollisionPrefix.Length..]));
                return original.Length > 0 && !original.Contains('/') && !original.Contains('\\') && EncodeFileCollision(original) == name
                    ? original : name;
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException) { return name; }
        }
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || name.Length <= Prefix.Length) return name;
        try
        {
            string decoded = new UTF8Encoding(false, true).GetString(Convert.FromHexString(name[Prefix.Length..]));
            // Decode only a canonical escape of a genuinely unsupported name.
            return RequiresEncoding(decoded) && Encode(decoded).Equals(name, StringComparison.Ordinal) ? decoded : name;
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException) { return name; }
    }

    internal static string EncodeFileCollision(string name) => FileCollisionPrefix + Convert.ToHexString(Encoding.UTF8.GetBytes(name));

    internal static string DecodePath(string path) => string.Join('/', path.Replace('\\', '/').Split('/').Select(Decode));
}
