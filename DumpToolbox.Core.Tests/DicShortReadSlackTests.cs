using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicShortReadSlackTests
{
    [Theory]
    [InlineData("ordinary")]
    [InlineData("metadata")]
    [InlineData("existing-capture")]
    [InlineData("wrong-md5")]
    [InlineData("wrong-sha1")]
    [InlineData("no-strong-hash")]
    [InlineData("missing-source")]
    [InlineData("wrong-length")]
    [InlineData("image-source")]
    [InlineData("fragmented")]
    [InlineData("shared")]
    [InlineData("mode2")]
    [InlineData("protected-capture")]
    [InlineData("wrong-geometry")]
    public async Task ShortReadHistoryNeedsCompleteOrdinaryEvidenceAndEveryHash(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            // Explicit expected origins distinguish small initial reads, full
            // direct writes, sector-aligned reads, and older surviving suffixes.
            int[] lengths = [6204, 8192 + 7000, 8192 + 1024, 768, 8192 + 2188, 4096,
                8192 + 5120, 7999, 8192 + 33, 8192, 8192 + 544];
            var random = new Random(73019);
            var data = lengths.Select(n => { var b = new byte[n]; random.NextBytes(b); return b; }).ToArray();
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            uint start = 20;
            for (int n = 0; n < data.Length; n++)
            {
                var e = new SkeletonContentEntry($"/f{n}.dat", start, data[n].Length, null, null, RequiresSource: true);
                string source = Path.Combine(root, $"f{n}.dat"); File.WriteAllBytes(source, data[n]);
                entries.Add(e); matches[e.Path] = new(e, source, "", false);
                start += (uint)((data[n].Length + 2047) / 2048) + 1;
            }
            entries.Add(new("/empty.dat", start, 0, null, null, RequiresSource: true));
            int count = (int)start + 2; byte[] baseline = new byte[count * 2352];
            for (int lba = 0; lba < count; lba++) Frame(baseline, lba, new byte[2048]);
            for (int n = 0; n < data.Length; n++)
                for (int pos = 0; pos < data[n].Length; pos += 2048)
                {
                    var user = new byte[2048]; data[n].AsSpan(pos, Math.Min(2048, data[n].Length - pos)).CopyTo(user);
                    Frame(baseline, entries[n].ExtentLba + pos / 2048, user);
                }
            long Tail(int n) => entries[n].ExtentLba + data[n].Length / 2048;
            // Nonzero reserved bytes must be preserved while parity is rebuilt.
            baseline.AsSpan((int)Tail(4) * 2352 + 2068, 8).Fill(0x33);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(baseline.AsSpan((int)Tail(4) * 2352, 2352));
            byte[] expected = (byte[])baseline.Clone();
            void Residue(int file, int origin, int offset)
            {
                int eof = data[file].Length % 2048;
                var frame = expected.AsSpan((int)Tail(file) * 2352, 2352);
                data[origin].AsSpan(offset, 2048 - eof).CopyTo(frame[(16 + eof)..]);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);
            }
            Residue(2, 0, 1024); Residue(4, 0, 2188); Residue(6, 0, 5120);
            Residue(8, 7, 33); Residue(10, 7, 544);
            IReadOnlyList<ImageBytePatch>? metadata = null;
            if (scenario == "metadata")
            {
                byte[] before = baseline.AsSpan(2352, 2352).ToArray();
                expected[2352 + 123] = 0x79;
                SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(2352, 2352));
                metadata = [new(2352, before, expected.AsSpan(2352, 2352).ToArray())];
            }
            if (scenario == "existing-capture")
                expected.AsSpan((int)Tail(4) * 2352, 2352).CopyTo(baseline.AsSpan((int)Tail(4) * 2352));
            var inspection = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352, 2352, 0, count,
                entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator,
                Crc32.Compute(expected).ToString("x8"), Convert.ToHexString(MD5.HashData(expected)), Convert.ToHexString(SHA1.HashData(expected)));
            switch (scenario)
            {
                case "wrong-md5": inspection = inspection with { ExpectedImageMd5 = new string('0', 32) }; break;
                case "wrong-sha1": inspection = inspection with { ExpectedImageSha1 = new string('0', 40) }; break;
                case "no-strong-hash": inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null }; break;
                case "missing-source": matches.Remove(entries[1].Path); break;
                case "wrong-length": File.WriteAllBytes(matches[entries[0].Path].SourcePath, data[0][..^1]); break;
                case "image-source": matches[entries[0].Path] = matches[entries[0].Path] with { SourceImageLba = 0 }; break;
                case "fragmented": inspection = inspection with { Entries = entries.Select((e, n) => n == 0 ? e with
                    { Extents = [new(e.ExtentLba, 2048, 1, false), new(e.ExtentLba + 1, e.DataLength - 2048, 3, false)] } : e).ToArray() }; break;
                case "shared": inspection = inspection with { Entries = entries.Concat([entries[2] with { Path = "/shared.dat" }]).ToArray() }; break;
                case "mode2":
                    var user = baseline.AsSpan((int)Tail(4) * 2352 + 16, 2048).ToArray();
                    SkeletonResurrectionService.BuildMode2Form1Sector(Tail(4), user, 0, 0, 8, 0, baseline.AsSpan((int)Tail(4) * 2352, 2352)); break;
                case "protected-capture":
                case "existing-capture": inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { Tail(4) } }; break;
                case "wrong-geometry": baseline = baseline.Concat(new byte[2352]).ToArray(); break;
            }
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, baseline);
            var result = await new DicEofSlackRecoveryService().TryRecoverAsync(inspection, matches, path, metadataPatches: metadata);
            bool success = scenario is "ordinary" or "metadata" or "existing-capture";
            Assert.Equal(success, result is not null);
            Assert.Equal(success ? expected : baseline, File.ReadAllBytes(path));
            if (success) Assert.Equal(path, result!.FilePath);
            Assert.Empty(Directory.GetFiles(root, "*.combined-eof-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Frame(byte[] image, long lba, byte[] user)
        => SkeletonResurrectionService.BuildMode1Sector(lba, user, image.AsSpan((int)lba * 2352, 2352));
}
