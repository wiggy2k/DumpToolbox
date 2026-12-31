using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class Mode1PageCounterTailTests
{
    [Theory]
    [InlineData("direct", false)][InlineData("direct", true)]
    [InlineData("raw", false)][InlineData("cooked", false)]
    [InlineData("md5", false)][InlineData("body", false)]
    [InlineData("sha1", false)]
    [InlineData("no-rid", false)][InlineData("framing", false)]
    [InlineData("payload", false)][InlineData("size", false)][InlineData("no-strong", false)]
    public async Task SparseRunoutCountersRequireCompleteHashesAndRetainRecorderBytes(string scenario, bool partial)
    {
        string root = Path.Combine(Path.GetTempPath(), "page-counter-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int volume = 40, count = volume + 314;
            var pages = Enumerable.Range(0, count).Select(_ => new byte[2048]).ToArray();
            pages[16][0] = 1; "CD001"u8.CopyTo(pages[16].AsSpan(1)); pages[16][6] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(pages[16].AsSpan(80), volume);
            BinaryPrimitives.WriteUInt32BigEndian(pages[16].AsSpan(84), volume);
            pages[16][129] = pages[16][130] = 8;
            pages[17][0] = 255; "CD001"u8.CopyTo(pages[17].AsSpan(1)); pages[17][6] = 1;
            Encoding.ASCII.GetBytes("ordinary file payload").CopyTo(pages[30], 0);
            if (scenario != "no-rid") "RID01\0\0\0test recorder and serial"u8.CopyTo(pages[count - 2]);
            byte[] baseline = new byte[count * 2352];
            for (int lba = 0; lba < count; lba++) SkeletonResurrectionService.BuildMode1Sector(lba, pages[lba], baseline.AsSpan(lba * 2352, 2352));
            byte[] expected = baseline.ToArray(); var stampPositions = new List<(int Lba, int At)>();
            // Independent raw-domain fixture: three starts, then a 4 KiB stride.
            for (int page = 3; page < 16; page++)
            {
                long offset = (volume + 150L) * 2352 + 44 + (page - 3) * 4096;
                int lba = (int)(offset / 2352), at = (int)(offset % 2352);
                if (at < 16 || at + 4 > 2064) continue;
                expected[offset] = (byte)page; stampPositions.Add((lba, at));
            }
            foreach (int lba in stampPositions.Select(p => p.Lba).Distinct()) SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(lba * 2352, 2352));
            if (partial) foreach (var p in stampPositions.Take(2))
            { baseline[p.Lba * 2352 + p.At] = expected[p.Lba * 2352 + p.At]; SkeletonResurrectionService.RebuildForm1ProtectionFields(baseline.AsSpan(p.Lba * 2352, 2352)); }
            if (scenario == "body") { baseline[30 * 2352 + 19] ^= 1; SkeletonResurrectionService.RebuildForm1ProtectionFields(baseline.AsSpan(30 * 2352, 2352)); }
            if (scenario == "framing") baseline[(volume + 150) * 2352 + 13] ^= 1;
            if (scenario == "payload") { baseline[(volume + 150) * 2352 + 17] = 0xff; SkeletonResurrectionService.RebuildForm1ProtectionFields(baseline.AsSpan((volume + 150) * 2352, 2352)); }
            string image = Path.Combine(root, "source.bin"), targetPath = Path.Combine(root, "reference.bin");
            File.WriteAllBytes(image, baseline); File.WriteAllBytes(targetPath, expected);
            var hashes = await new HashCalculationService().CalculateAsync(targetPath, new());
            var target = new HashTarget(expected.Length + (scenario == "size" ? 2352 : 0), Convert.ToUInt32(hashes.Hashes["CRC32"], 16),
                scenario == "no-strong" ? null : scenario == "md5" ? new string('0', 32) : hashes.Hashes["MD5"],
                Sha1: scenario == "no-strong" ? null : scenario == "sha1" ? new string('0', 40) : hashes.Hashes["SHA-1"]);
            bool accepted;
            string output = image;
            if (scenario is "raw" or "cooked")
            {
                string source = image;
                if (scenario == "cooked")
                { source = Path.Combine(root, "source.iso"); using var iso = File.Create(source); for (int lba = 0; lba < count; lba++) iso.Write(baseline, lba * 2352 + 16, 2048); }
                output = Path.Combine(root, "output.bin");
                var converted = await new Iso2BinService().ConvertAsync(source, output, Iso2BinModeSelection.Mode1, target: target);
                var actual = await new HashCalculationService().CalculateAsync(output, new());
                accepted = actual.Hashes["MD5"] == hashes.Hashes["MD5"];
                Assert.Equal(baseline, File.ReadAllBytes(image));
            }
            else accepted = await new Mode1PageCounterTailRecoveryService().TryRecoverAsync(image, target) is not null;
            bool wanted = scenario is "direct" or "raw" or "cooked";
            Assert.Equal(wanted, accepted); Assert.Equal(wanted ? expected : baseline, File.ReadAllBytes(output));
            Assert.True(baseline.AsSpan((count - 2) * 2352, 2352).SequenceEqual(File.ReadAllBytes(output).AsSpan((count - 2) * 2352, 2352)));
            Assert.Empty(Directory.GetFiles(root, "*.page-counter-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
}
