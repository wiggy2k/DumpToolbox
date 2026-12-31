using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class SourceImageEofSlackTests
{
    [Theory]
    [InlineData(0, "match")]
    [InlineData(1, "match")]
    [InlineData(2, "match")]
    [InlineData(1, "md5")]
    [InlineData(2, "sha1")]
    [InlineData(1, "crc")]
    [InlineData(1, "no-log")]
    [InlineData(2, "different-names")]
    [InlineData(1, "changed-payload")]
    [InlineData(1, "preserved-tail")]
    [InlineData(2, "occupied")]
    [InlineData(1, "already-matches")]
    public async Task SourceSlackIsAnOptionalWholeTargetVerifiedFallback(int mode, string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "source-eof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pages = Enumerable.Range(0, 24).Select(_ => new byte[2048]).ToArray();
            var pvd = pages[16]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "TEST"u8.CopyTo(pvd.AsSpan(40)); Both(pvd.AsSpan(80), 24);
            pvd[120] = pvd[123] = pvd[124] = pvd[127] = 1; pvd[129] = pvd[130] = 8;
            Record(pvd.AsSpan(156), 20, 2048, true, [0]);
            pages[17][0] = 255; "CD001"u8.CopyTo(pages[17].AsSpan(1)); pages[17][6] = 1;
            int at = Record(pages[20], 20, 2048, true, [0]);
            at += Record(pages[20].AsSpan(at), 20, 2048, true, [1]);
            at += Record(pages[20].AsSpan(at), 21, 4, false, "A.BIN;1"u8.ToArray());
            Record(pages[20].AsSpan(at), 22, 4, false, "B.BIN;1"u8.ToArray());
            byte[] data = [1, 3, 5, 7]; data.CopyTo(pages[21], 0); data.CopyTo(pages[22], 0);
            pages[21].AsSpan(4).Fill(0x55); pages[22].AsSpan(4).Fill(0x77);
            byte[] wanted = Image(pages, mode), source = wanted.ToArray();
            int sector = mode == 0 ? 2048 : 2352, user = mode == 0 ? 0 : mode == 1 ? 16 : 24;
            if (scenario == "different-names")
            {
                source[20 * sector + user + 68 + 33] = (byte)'X';
                source[20 * sector + user + at + 33] = (byte)'Y';
            }
            if (scenario == "changed-payload") source[21 * sector + user] ^= 1;
            string donor = Path.Combine(root, "source.bin"), skeleton = Path.Combine(root, "disc.skeleton"), output = Path.Combine(root, "rebuilt.bin");
            File.WriteAllBytes(donor, source);
            var erased = pages.Select(p => p.ToArray()).ToArray();
            foreach (int n in new[] { 21, 22 })
            {
                if (scenario == "already-matches") erased[n].AsSpan(0, 4).Clear();
                else erased[n].AsSpan().Clear();
            }
            if (scenario == "preserved-tail") erased[21][4] = 0x66;
            File.WriteAllBytes(skeleton, Image(erased, mode));
            string target = Path.Combine(root, "expected.bin"); File.WriteAllBytes(target, wanted);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            if (scenario != "no-log") File.WriteAllText(Path.Combine(root, "disc.log"),
                $"<rom name=\"disc.bin\" size=\"{wanted.Length}\" crc=\"{(scenario == "crc" ? "00000000" : h.Hashes["CRC32"])}\" md5=\"{(scenario == "md5" ? new string('0',32) : h.Hashes["MD5"])}\" sha1=\"{(scenario == "sha1" ? new string('0',40) : h.Hashes["SHA-1"])}\" />");
            string sha = Convert.ToHexString(SHA1.HashData(data));
            var entries = new List<SkeletonContentEntry> { new("/A.BIN", 21, 4, sha, null, RequiresSource: true),
                new("/B.BIN", 22, 4, sha, null, RequiresSource: true) };
            if (scenario == "occupied") entries.Add(new("/OTHER.BIN", 21, 4, sha, null));
            var i = new SkeletonInspectionResult(skeleton, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                sector, 0, 24, entries, "TEST", entries.Count, 0);
            var svc = new SkeletonResurrectionService(); var matches = await svc.MatchSourceImageAsync(i, donor, useHistoryDatabase: false);
            if (scenario is not ("different-names" or "changed-payload"))
            { Assert.Equal(21, matches["/A.BIN"].SourceImageLba); Assert.Equal(22, matches["/B.BIN"].SourceImageLba); }
            var messages = new List<string>(); await svc.ResurrectAsync(i, matches, output, false, activity: new Sink(messages));
            bool good = scenario is "match" or "already-matches";
            Assert.Equal(good, File.ReadAllBytes(output).SequenceEqual(wanted));
            if (scenario == "match") Assert.Contains(messages, m => m.Contains("accepted the verified candidate"));
            else Assert.DoesNotContain(messages, m => m.Contains("accepted the verified candidate"));
            if (scenario == "preserved-tail") Assert.Equal(0x66, File.ReadAllBytes(output)[21 * sector + user + 4]);
            if (scenario == "already-matches") Assert.DoesNotContain(messages, m => m.Contains("Normal rebuild did not match"));
            Assert.Equal(source, File.ReadAllBytes(donor)); Assert.Empty(Directory.GetFiles(root, "*.source-eof-*"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> b, uint n)
    { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
    private static int Record(Span<byte> b, uint lba, uint length, bool directory, byte[] id)
    {
        int n = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0); b[0] = (byte)n; Both(b[2..], lba); Both(b[10..], length);
        b[25] = directory ? (byte)2 : (byte)0; b[28] = b[31] = 1; b[32] = (byte)id.Length; id.CopyTo(b[33..]); return n;
    }
    private static byte[] Image(byte[][] pages, int mode)
    {
        if (mode == 0) return pages.SelectMany(p => p).ToArray();
        var result = new byte[pages.Length * 2352];
        for (int n = 0; n < pages.Length; n++)
            if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, pages[n], result.AsSpan(n * 2352, 2352));
            else SkeletonResurrectionService.BuildMode2Form1Sector(n, pages[n], 0, 0, 8, 0, result.AsSpan(n * 2352, 2352));
        return result;
    }
    private sealed class Sink(List<string> rows) : IProgress<string> { public void Report(string s) => rows.Add(s); }
}
