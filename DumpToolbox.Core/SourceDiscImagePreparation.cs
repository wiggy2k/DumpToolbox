using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core;

public sealed record PreparedSourceDiscImage(string Path, bool ExactRawSectors, IReadOnlyList<string> Warnings);

public static class SourceDiscImagePreparation
{
    private static readonly SemaphoreSlim Gate = new(1);

    public static async Task<PreparedSourceDiscImage> PrepareAsync(string sourcePath,
        CancellationToken cancellationToken = default)
    {
        string source = System.IO.Path.GetFullPath(sourcePath);
        string extension = System.IO.Path.GetExtension(source).ToLowerInvariant();
        if (extension is not (".nrg" or ".mds" or ".mdf" or ".cdi")) return new(source, true, []);
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string dataPath = source;
            long offset, count;
            int stored, outputSize;
            bool exact = true;
            var warnings = new List<string>();
            Func<string, Task>? convert = null;
            long convertedIndex = 0;
            if (extension == ".nrg")
            {
                var service = new Nrg2BinService();
                var inspection = await service.AnalyzeAsync(source, cancellationToken).ConfigureAwait(false);
                var track = inspection.Tracks.FirstOrDefault(t => t.Kind != NrgTrackKind.Audio)
                    ?? throw new InvalidOperationException("The NRG contains no data track to scan.");
                offset = track.SourceOffset + track.PregapSectors * track.StoredSectorSize;
                count = track.SectorCount - track.PregapSectors;
                stored = track.StoredSectorSize;
                outputSize = stored == 2048 ? 2048 : 2352;
                exact = stored is 2352 or 2448;
                if (stored == 2336)
                {
                    convertedIndex = track.OutputIndex01Sector;
                    convert = async path => { await service.ConvertAsync(source, path, cancellationToken: cancellationToken).ConfigureAwait(false); };
                }
                warnings.AddRange(inspection.Warnings);
                if (inspection.Tracks.Count(t => t.Kind != NrgTrackKind.Audio) > 1)
                    warnings.Add("This container has multiple data tracks; the source scan uses its first data track.");
            }
            else if (extension is ".mds" or ".mdf")
            {
                string descriptor = extension == ".mds" ? source : System.IO.Path.ChangeExtension(source, ".mds");
                if (!File.Exists(descriptor))
                    return new(source, true, ["No companion MDS was found; the MDF must be readable as a plain 2048-byte ISO or 2352-byte BIN. An MDS descriptor is required for interleaved subchannel or complex track layouts."]);
                var inspection = await new Mdf2BinService().AnalyzeAsync(descriptor,
                    extension == ".mdf" ? source : null, cancellationToken).ConfigureAwait(false);
                var track = inspection.Tracks.FirstOrDefault(t => !t.Mode.Equals("AUDIO", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("The MDS/MDF contains no data track to scan.");
                source = descriptor;
                dataPath = inspection.MdfPath;
                offset = checked((long)track.MdfIndex01Offset);
                count = track.DataSectors;
                stored = track.StoredSectorSize;
                outputSize = 2352;
                warnings.AddRange(inspection.Warnings);
                if (inspection.Tracks.Count(t => !t.Mode.Equals("AUDIO", StringComparison.OrdinalIgnoreCase)) > 1)
                    warnings.Add("This container has multiple data tracks; the source scan uses its first data track.");
            }
            else
            {
                var service = new Cdi2BinService();
                var inspection = await service.AnalyzeAsync(source, cancellationToken).ConfigureAwait(false);
                var track = inspection.Tracks.FirstOrDefault(t => t.Kind != CdiTrackKind.Audio)
                    ?? throw new InvalidOperationException("The CDI contains no data track to scan.");
                offset = track.SourceOffset + track.PregapSectors * track.StoredSectorSize;
                count = track.DataSectors;
                stored = track.StoredSectorSize;
                outputSize = stored == 2048 ? 2048 : 2352;
                exact = stored is 2352 or 2448 or 2368;
                if (stored == 2336)
                {
                    convertedIndex = track.OutputIndex01Sector;
                    convert = async path => { await service.ConvertAsync(source, path, System.IO.Path.ChangeExtension(path, ".cue"), false, cancellationToken: cancellationToken).ConfigureAwait(false); };
                }
                warnings.AddRange(inspection.Warnings);
                if (inspection.Tracks.Count(t => t.Kind != CdiTrackKind.Audio) > 1)
                    warnings.Add("This container has multiple data tracks; the source scan uses its first data track.");
            }
            if (count <= 0 || offset < 0 || stored < outputSize && convert is null)
                throw new InvalidDataException("The container does not expose a supported data-track layout.");
            string identity = "source-image-v1|" + Fingerprint(source) + "|" + Fingerprint(dataPath) + $"|{offset}|{count}|{stored}";
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
            string root = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DumpToolbox", "SourceImages", key);
            string prepared = System.IO.Path.Combine(root, outputSize == 2048 ? "data.iso" : "data.bin");
            long bytes = checked(count * outputSize);
            if (!File.Exists(prepared) || new FileInfo(prepared).Length != bytes)
            {
                Directory.CreateDirectory(root);
                string partial = prepared + "." + Guid.NewGuid().ToString("N") + ".partial";
                string? converted = null;
                try
                {
                    if (convert is not null)
                    {
                        converted = System.IO.Path.Combine(root, "converted-" + Guid.NewGuid().ToString("N") + ".bin");
                        await convert(converted).ConfigureAwait(false);
                        dataPath = converted; offset = convertedIndex * 2352; stored = 2352;
                    }
                    await using (var input = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
                    {
                        if (checked(offset + count * stored) > input.Length) throw new InvalidDataException("The data track extends beyond its source file.");
                        input.Position = offset;
                        byte[] buffer = new byte[stored * 512];
                        for (long remaining = count; remaining > 0;)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int sectors = (int)Math.Min(512, remaining);
                            await input.ReadExactlyAsync(buffer.AsMemory(0, sectors * stored), cancellationToken).ConfigureAwait(false);
                            if (stored == outputSize)
                                await output.WriteAsync(buffer.AsMemory(0, sectors * stored), cancellationToken).ConfigureAwait(false);
                            else
                                for (int sector = 0; sector < sectors; sector++)
                                    await output.WriteAsync(buffer.AsMemory(sector * stored, outputSize), cancellationToken).ConfigureAwait(false);
                            remaining -= sectors;
                        }
                    }
                    File.Move(partial, prepared, true);
                }
                finally
                {
                    File.Delete(partial);
                    if (converted is not null) { File.Delete(converted); File.Delete(System.IO.Path.ChangeExtension(converted, ".cue")); }
                }
            }
            warnings.Add($"Read {extension.TrimStart('.').ToUpperInvariant()} source through its data-track cache; original container files were left unchanged.");
            return new(prepared, exact && outputSize == 2352, warnings);
        }
        finally { Gate.Release(); }
    }

    private static string Fingerprint(string path)
    {
        var file = new FileInfo(path);
        return $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
    }
}
