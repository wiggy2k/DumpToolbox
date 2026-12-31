using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinRawTerminalBlankTests
{
    [Theory]
    [InlineData("match", 1)]
    [InlineData("match", 2)]
    [InlineData("sha-only", 1)]
    [InlineData("md5", 1)]
    [InlineData("sha1", 1)]
    [InlineData("crc-only", 1)]
    [InlineData("inside-volume", 1)]
    [InlineData("live-extent", 1)]
    [InlineData("path-table", 1)]
    [InlineData("malformed-directory", 1)]
    [InlineData("third-sector", 3)]
    [InlineData("cancel", 1)]
    public async Task OnlyBoundedUnallocatedTerminalFramesCanChangeAndEveryHashIsRequired(string scenario, int repaired)
    {
        string root = Path.Combine(Path.GetTempPath(), "raw-terminal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pages = Enumerable.Range(0, 26).Select(n => Enumerable.Repeat((byte)(n + 1), 2048).ToArray()).ToArray();
            var pvd = pages[16]; Array.Clear(pvd); pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Both(pvd.AsSpan(80), scenario == "inside-volume" ? 26u : 22u);
            BinaryPrimitives.WriteUInt16LittleEndian(pvd.AsSpan(128), 2048); BinaryPrimitives.WriteUInt16BigEndian(pvd.AsSpan(130), 2048);
            Record(pvd.AsSpan(156), 20, 2048, true, [0]);
            Array.Clear(pages[17]); pages[17][0] = 255; "CD001"u8.CopyTo(pages[17].AsSpan(1)); pages[17][6] = 1;
            Array.Clear(pages[20]); int at = Record(pages[20], 20, 2048, true, [0]);
            at += Record(pages[20].AsSpan(at), 20, 2048, true, [1]);
            Record(pages[20].AsSpan(at), scenario == "live-extent" ? 25u : 21u, 2048, false, "A.BIN;1"u8.ToArray());
            if (scenario == "path-table") { Both(pvd.AsSpan(132), 2048); BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 25); }
            if (scenario == "malformed-directory") pages[20][at + 32] = 255;
            byte[] source = new byte[26 * 2352];
            for (int lba = 0; lba < 26; lba++) SkeletonResurrectionService.BuildMode1Sector(lba, pages[lba], source.AsSpan(lba * 2352, 2352));
            for (int lba = 23; lba < 26; lba++) source.AsSpan(lba * 2352, 2352).Fill((byte)(0xA0 + lba));
            byte[] expected = source.ToArray();
            for (int n = 1; n <= repaired; n++) SkeletonResurrectionService.BuildMode1Sector(26 - n, new byte[2048], expected.AsSpan((26 - n) * 2352, 2352));
            var target = new HashTarget(expected.Length, Crc32.Compute(expected), Convert.ToHexString(MD5.HashData(expected)), Sha1: Convert.ToHexString(SHA1.HashData(expected)));
            target = scenario switch { "md5" => target with { Md5 = new string('0', 32) }, "sha1" => target with { Sha1 = new string('0', 40) },
                "crc-only" => target with { Md5 = null, Sha1 = null }, "sha-only" => target with { Md5 = null }, _ => target };
            string input = Path.Combine(root, "source.bin"), output = Path.Combine(root, "output.bin"); File.WriteAllBytes(input, source);
            using var stop = new CancellationTokenSource(); var log = new List<string>();
            var sink = new Sink(s => { log.Add(s); if (scenario == "cancel" && s.StartsWith("Raw terminal recovery: testing")) stop.Cancel(); });
            if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Auto, target: target, activity: sink, cancellationToken: stop.Token));
            else
            {
                var result = await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Auto, target: target, activity: sink);
                bool accepted = scenario is "match" or "sha-only";
                Assert.Equal(accepted, result.TargetVerification!.Matched);
                Assert.Equal(accepted ? expected : source, File.ReadAllBytes(output));
                if (accepted) Assert.Contains(log, s => s.Contains("Raw terminal recovery matched"));
            }
            Assert.Equal(source, File.ReadAllBytes(input)); Assert.Empty(Directory.GetFiles(root, "*.terminal-blank-*"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> b, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
    private static int Record(Span<byte> b, uint lba, uint bytes, bool directory, byte[] name)
    {
        int length = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); b[0] = (byte)length; Both(b[2..], lba); Both(b[10..], bytes);
        b[25] = directory ? (byte)2 : (byte)0; b[28] = b[31] = 1; b[32] = (byte)name.Length; name.CopyTo(b[33..]); return length;
    }
    private sealed class Sink(Action<string> write) : IProgress<string> { public void Report(string s) => write(s); }
}
