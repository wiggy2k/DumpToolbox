using System.Globalization;
using System.Security.Cryptography;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal const string CoveredDicAllocationMatchMethod = "DIC logged enclosing ordinary-file allocation; Joliet identity unresolved";

    // A large ordinary file can deliberately cover other ISO file allocations.
    // Reuse only its logged physical subrange, never its name or ISO metadata.
    internal static void MatchDicCoveredAllocationPayloads(SkeletonInspectionResult inspection,
        Dictionary<string, SkeletonSourceMatch> matches, string sources, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba < 0 ||
            inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Directory.Exists(sources)) return;

        string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool Ordinary(string path)
        {
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return false;
            for (FileSystemInfo? info = new FileInfo(full); info is not null;
                info = info is FileInfo file ? file.Directory : ((DirectoryInfo)info).Parent)
                if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
            return true;
        }
        bool Simple(SkeletonContentEntry e) => e.CanRestore && !e.IsSpecial && !e.IsEmpty &&
            !e.ContainsMode2Form2 && (e.IsoFileFlags & 0x86) == 0 && e.DataLength is > 0 and <= 1024L * 1024 * 1024 &&
            e.ExtentLba >= inspection.BaseLba && e.ExtentLba - inspection.BaseLba + (e.DataLength + 2047) / 2048 <= inspection.SectorCount &&
            (e.IsoRecordExtentLba is null || e.IsoRecordExtentLba == e.ExtentLba) &&
            (e.PhysicalSectorCount == 0 || e.PhysicalSectorCount == (e.DataLength + 2047) / 2048) &&
            (e.Extents is null || e.Extents.Count == 0 || e.Extents.Count == 1 &&
                e.Extents[0].ExtentLba == e.ExtentLba && e.Extents[0].DataLength == e.DataLength && !e.Extents[0].ContainsMode2Form2);

        var missingEntries = inspection.Entries.Where(e => e.RequiresSource && !matches.ContainsKey(e.Path) && Simple(e)).ToArray();
        if (missingEntries.Length == 0) return;
        var donors = matches.Values.Where(m => Simple(m.Entry) && !m.IsXa && m.GeneratedPayload is null &&
            m.SourceImageLba is null && m.SourceImageExtents is not { Count: > 0 } && m.CatalogueSource is null &&
            m.SourceZeroPaddingBytes == 0 && m.SourceFilesystem is null &&
            (m.SourceLength is null || m.SourceLength == m.Entry.DataLength) && Ordinary(m.SourcePath) &&
            new FileInfo(m.SourcePath).Length == m.Entry.DataLength).ToArray();
        long generatedBytes = 0; int recovered = 0;
        foreach (var entry in missingEntries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.DataLength > 8 * 1024 * 1024 || generatedBytes + entry.DataLength > 32 * 1024 * 1024 || recovered >= 256) continue;
            var candidates = donors.Where(m => m.Entry.ExtentLba <= entry.ExtentLba &&
                ((long)entry.ExtentLba - m.Entry.ExtentLba) * 2048 + entry.DataLength <= m.Entry.DataLength).Take(17).ToArray();
            if (candidates.Length is 0 or > 16) continue;
            byte[]? payload = null; bool agree = true;
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var input = File.OpenRead(candidate.SourcePath);
                    if (input.Length != candidate.Entry.DataLength) { agree = false; break; }
                    input.Position = ((long)entry.ExtentLba - candidate.Entry.ExtentLba) * 2048;
                    var slice = new byte[checked((int)entry.DataLength)]; input.ReadExactly(slice);
                    if (payload is null) payload = slice;
                    else if (!payload.AsSpan().SequenceEqual(slice)) { agree = false; break; }
                }
                catch (IOException) { agree = false; break; }
            }
            if (!agree || payload is null) continue;
            string sha1 = Convert.ToHexString(SHA1.HashData(payload)).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(entry.Sha1) && !entry.Sha1.Equals(sha1, StringComparison.OrdinalIgnoreCase)) continue;
            matches[entry.Path] = new(entry, candidates[0].SourcePath, sha1, false, CoveredDicAllocationMatchMethod,
                SourceLength: payload.Length, GeneratedPayload: payload);
            generatedBytes += payload.Length; recovered++;
        }
    }
}
