using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Finds an exact, manifest-hashed file inside an installer cabinet supplied by the user.</summary>
internal static class CabinetSourceRecovery
{
    internal const long MaximumRecoveredFileLength = 64L * 1024 * 1024;
    internal sealed record Member(string Name, uint Length);
    internal sealed record RecoveredFile(string MemberName, byte[] Payload, string Sha1);

    internal static IReadOnlyList<Member> ReadDirectory(Stream source)
    {
        Span<byte> header = stackalloc byte[36];
        source.Position = 0;
        source.ReadExactly(header);
        if (!header[..4].SequenceEqual("MSCF"u8) || header[25] != 1)
            throw new InvalidDataException("Not a supported Microsoft cabinet.");
        long cabinetLength = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        long fileTable = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        int folders = BinaryPrimitives.ReadUInt16LittleEndian(header[26..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
        int flags = BinaryPrimitives.ReadUInt16LittleEndian(header[30..]);
        // A missing companion cabinet must never be silently sought on disk.
        if ((flags & 3) != 0 || folders == 0 || cabinetLength > source.Length ||
            cabinetLength < 36 || fileTable < 36 || fileTable >= cabinetLength)
            throw new InvalidDataException("Incomplete or split cabinet.");
        source.Position = fileTable;
        var result = new List<Member>();
        Span<byte> record = stackalloc byte[16];
        for (int i = 0; i < count; i++)
        {
            if (source.Position > cabinetLength - record.Length)
                throw new InvalidDataException("Truncated cabinet directory.");
            source.ReadExactly(record);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(record);
            int folder = BinaryPrimitives.ReadUInt16LittleEndian(record[8..]);
            int attributes = BinaryPrimitives.ReadUInt16LittleEndian(record[14..]);
            var nameBytes = new List<byte>();
            int value;
            while ((value = source.Position < cabinetLength ? source.ReadByte() : -1) > 0)
            {
                if (nameBytes.Count >= 1024) throw new InvalidDataException("Cabinet member name too long.");
                nameBytes.Add((byte)value);
            }
            if (value < 0) throw new InvalidDataException("Truncated cabinet member name.");
            if (folder >= folders || folder >= 0xfffd || size == 0 || size > MaximumRecoveredFileLength)
                continue;
            // Non-UTF8 legacy code pages are ambiguous; leave those members unresolved.
            if ((attributes & 0x80) == 0 && nameBytes.Any(b => b >= 128)) continue;
            string name = new UTF8Encoding(false, true).GetString(nameBytes.ToArray());
            if (name.Length == 0 || name.StartsWith('@') || name.Any(char.IsControl)) continue;
            result.Add(new Member(name, size));
        }
        return result;
    }

    internal static string? FindDecoder()
    {
        string executable = OperatingSystem.IsWindows() ? "7z.exe" : "7z";
        var folders = new List<string?>
        {
            Environment.GetEnvironmentVariable("DUMPTOOLBOX_7ZIP_DIR"), AppContext.BaseDirectory
        };
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        if (OperatingSystem.IsWindows())
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip"));
        return folders.Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => Path.Combine(f!.Trim().Trim('"'), executable)).FirstOrDefault(File.Exists);
    }

    internal static async Task<IReadOnlyList<RecoveredFile>> RecoverAsync(
        Func<Stream> openCabinet,
        IReadOnlyDictionary<long, HashSet<string>> expected,
        string decoder,
        CancellationToken cancellationToken)
    {
        using Stream source = openCabinet();
        Member[] candidates = ReadDirectory(source).Where(m => expected.ContainsKey(m.Length)).Take(32).ToArray();
        if (candidates.Length == 0) return Array.Empty<RecoveredFile>();
        string directory = Path.Combine(Path.GetTempPath(), "DumpToolbox", "cabinet-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string cabinet = Path.Combine(directory, "source.cab");
            source.Position = 0;
            await using (var output = new FileStream(cabinet, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await source.CopyToAsync(output, 1024 * 1024, cancellationToken).ConfigureAwait(false);
            var recovered = new List<RecoveredFile>();
            long recoveredBytes = 0;
            foreach (Member member in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (recoveredBytes + member.Length > MaximumRecoveredFileLength) break;
                byte[]? payload = await ExtractMemberAsync(decoder, cabinet, member, cancellationToken).ConfigureAwait(false);
                if (payload is null) continue;
                string sha1 = Convert.ToHexString(SHA1.HashData(payload)).ToLowerInvariant();
                if (!expected[member.Length].Contains(sha1)) continue;
                recovered.Add(new RecoveredFile(member.Name, payload, sha1));
                recoveredBytes += payload.Length;
            }
            return recovered;
        }
        finally
        {
            // Only this invocation's unique scratch directory contains staged bytes.
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<byte[]?> ExtractMemberAsync(string decoder, string cabinet, Member member, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var start = new ProcessStartInfo(decoder)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "x", "-so", "-spd", "-bd", "-y", "-bse0", "-bsp0", cabinet, "--", member.Name })
            start.ArgumentList.Add(arg);
        using Process process = Process.Start(start) ?? throw new IOException("Could not start the cabinet decoder.");
        using var kill = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });
        try
        {
            Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
            byte[] payload = new byte[checked((int)member.Length)];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
            byte[] extra = new byte[1];
            int trailing = await process.StandardOutput.BaseStream.ReadAsync(extra, timeout.Token).ConfigureAwait(false);
            if (trailing != 0)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await error.ConfigureAwait(false);
                return null;
            }
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await error.ConfigureAwait(false);
            return process.ExitCode == 0 ? payload : null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
