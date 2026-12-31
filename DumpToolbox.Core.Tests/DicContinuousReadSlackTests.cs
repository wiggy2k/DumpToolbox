using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicContinuousReadSlackTests
{
    [Theory]
    [InlineData("ordinary", true)]
    [InlineData("existing-capture", true)]
    [InlineData("small-threshold", true)]
    [InlineData("wrong-crc", false)]
    [InlineData("wrong-md5", false)]
    [InlineData("wrong-sha1", false)]
    [InlineData("no-strong-hash", false)]
    [InlineData("wrong-writer", false)]
    [InlineData("wrong-size", false)]
    [InlineData("missing-source", false)]
    [InlineData("wrong-length", false)]
    [InlineData("image-source", false)]
    [InlineData("fragmented", false)]
    [InlineData("shared", false)]
    [InlineData("mode1", false)]
    [InlineData("capture", false)]
    public async Task ContinuousHistoryUsesOrdinaryReadsAndKeepsMediumFilePaddingZero(string scenario, bool accepted)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int[] lengths = [51200, 95, 100000, 47, 5000, 129];
            var random = new Random(241103);
            var data = lengths.Select(n => { var bytes = new byte[n]; random.NextBytes(bytes); return bytes; }).ToArray();
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            uint lba = 20;
            for (int n = 0; n < lengths.Length; n++)
            {
                var e = new SkeletonContentEntry($"/file{n}.bin", lba, lengths[n], null, null, RequiresSource: true);
                string source = Path.Combine(root, $"file{n}.bin"); File.WriteAllBytes(source, data[n]);
                entries.Add(e); matches[e.Path] = new(e, source, "", false); lba += (uint)((lengths[n] + 2047) / 2048);
            }
            int count = (int)lba + 2;
            var baseline = new byte[count * 2352];
            for (int n = 0; n < count; n++) Frame(baseline, n, new byte[2048]);
            var pvd = new byte[2048]; pvd[0] = pvd[6] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1));
            Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd, 8);
            Encoding.ASCII.GetBytes(scenario == "wrong-writer" ? "OTHER AUTHORING SOFTWARE" : "EASY CD CREATOR 4.2 (292)").CopyTo(pvd, 574);
            Frame(baseline, 16, pvd);
            for (int n = 0; n < data.Length; n++)
                for (int p = 0; p < data[n].Length; p += 2048)
                {
                    var bytes = new byte[2048]; data[n].AsSpan(p, Math.Min(2048, data[n].Length - p)).CopyTo(bytes);
                    Frame(baseline, entries[n].ExtentLba + p / 2048, bytes);
                }
            var expected = (byte[])baseline.Clone();
            void Suffix(int file, int destinationOffset, int origin, int originOffset, int length)
                => data[origin].AsSpan(originOffset, length).CopyTo(expected.AsSpan((int)(entries[file].ExtentLba + data[file].Length / 2048) * 2352 + 24 + destinationOffset, length));
            // Explicit source origins, including two generations in file3's tail.
            Suffix(1, 95, 0, 49152 + 95, 2048 - 95);
            Suffix(2, 1696, 2, 49152 + 1696, 2048 - 1696);
            Suffix(3, 47, 2, 98304 + 47, 1696 - 47);
            Suffix(3, 1696, 2, 49152 + 1696, 2048 - 1696);
            Suffix(5, 129, 4, 129, 2048 - 129);
            if (scenario == "small-threshold")
                foreach (int n in new[] { 1, 5 })
                    expected.AsSpan((int)(entries[n].ExtentLba + data[n].Length / 2048) * 2352 + 24 + data[n].Length % 2048,
                        2048 - data[n].Length % 2048).Clear();
            foreach (int n in new[] { 1, 2, 3, 5 })
                SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan((int)(entries[n].ExtentLba + data[n].Length / 2048) * 2352, 2352));
            var inspection = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352, 2352, 0, count,
                entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator,
                Crc32.Compute(expected).ToString("x8"), Convert.ToHexString(MD5.HashData(expected)), Convert.ToHexString(SHA1.HashData(expected)));
            long captured = entries[1].ExtentLba;
            if (scenario is "capture" or "existing-capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { captured } };
            if (scenario == "existing-capture") expected.AsSpan((int)captured * 2352, 2352).CopyTo(baseline.AsSpan((int)captured * 2352));
            if (scenario == "wrong-crc") inspection = inspection with { ExpectedImageCrc32 = "00000000" };
            if (scenario == "wrong-md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
            if (scenario == "wrong-sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
            if (scenario == "no-strong-hash") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (scenario == "missing-source") matches.Remove(entries[0].Path);
            if (scenario == "wrong-length") File.WriteAllBytes(matches[entries[0].Path].SourcePath, data[0][..^1]);
            if (scenario == "image-source") matches[entries[0].Path] = matches[entries[0].Path] with { SourceImageLba = 0 };
            if (scenario == "fragmented") inspection = inspection with { Entries = entries.Select((e, n) => n == 0 ? e with { Extents = [new(e.ExtentLba, 2048, 1, false), new(e.ExtentLba + 1, e.DataLength - 2048, 24, false)] } : e).ToArray() };
            if (scenario == "shared") inspection = inspection with { Entries = entries.Concat([entries[0] with { Path = "/shared.bin" }]).ToArray() };
            if (scenario == "mode1") SkeletonResurrectionService.BuildMode1Sector(captured, new byte[2048], baseline.AsSpan((int)captured * 2352, 2352));
            if (scenario == "wrong-size") baseline = baseline.Concat(new byte[2352]).ToArray();
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, baseline);
            var result = await new DicContinuousReadSlackRecoveryService().TryRecoverAsync(inspection, matches, path);
            Assert.Equal(accepted, result is not null);
            Assert.Equal(accepted ? expected : baseline, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(root, "*.continuous-read-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Frame(byte[] image, long lba, byte[] payload)
        => SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, image.AsSpan((int)lba * 2352, 2352));
}
