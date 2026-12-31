using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicUniformTailFillRecoveryTests
{
    [Theory]
    [InlineData(1, 0x6c)]
    [InlineData(1, 0xff)]
    [InlineData(2, 0x37)]
    public async Task SharedRecoverySelectsUniformByteAndLengthUsingEveryHash(int mode, int fill)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            byte[] baseline = Image(mode), target = Image(mode, (byte)fill);
            string image = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(image, baseline);
            var inspection = Inspection(image, target);
            // A captured header/subheader does not constrain the missing payload;
            // this recovery retains those framing bytes exactly.
            inspection = inspection with
            {
                DicRawHeaderOverrides = new Dictionary<long, byte[]> { [23] = baseline.AsSpan(23 * 2352 + 12, 4).ToArray() },
                DicXaSubheaderOverrides = mode == 2 ? new Dictionary<long, byte[]> { [23] = baseline.AsSpan(23 * 2352 + 16, 8).ToArray() } : null
            };
            var hashes = await new HashCalculationService().CalculateAsync(image, new());
            var messages = new List<string>();
            var actual = await new DicRebuildRecoveryService().TryRecoverAsync(inspection,
                new SkeletonResurrectionResult(image, 1, 0, baseline.Length), new Dictionary<string, SkeletonSourceMatch>(), root,
                new DicJolietNameUpdateResult(false, 0, 0, 0, "unused", []), false, hashes, new Messages(messages));
            Assert.True(actual); Assert.Equal(target, File.ReadAllBytes(image));
            Assert.Contains(messages, m => m.Contains("UNIFORM TAIL MATCHED:"));
            Assert.Empty(Directory.GetFiles(root, "*.uniform-tail-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("md5")]
    [InlineData("sha1")]
    [InlineData("no-strong-hash")]
    [InlineData("allocated")]
    [InlineData("split-extent")]
    [InlineData("capture")]
    [InlineData("error-capture")]
    [InlineData("raw-fault")]
    [InlineData("nonblank")]
    [InlineData("unrelated-difference")]
    public async Task RejectsUnverifiedOrProtectedCandidatesWithoutChangingOutput(string kind)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            byte[] baseline = Image(1), target = Image(1, 0x6c);
            if (kind == "nonblank") baseline = Image(1, 0x55);
            if (kind == "unrelated-difference") target[100] ^= 1;
            string image = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(image, baseline);
            var inspection = Inspection(image, target);
            if (kind == "error-capture")
            {
                string log = Path.Combine(root, "disc_mainError.txt"); var text = new System.Text.StringBuilder("========== LBA[23, test] Main Channel ==========\n");
                for (int p = 0; p < 2352; p += 16) text.AppendLine($"{p:X4}: {Convert.ToHexString(baseline, 23 * 2352 + p, 16).Chunk(2).Select(x => new string(x)).Aggregate((a, b) => a + " " + b)} ");
                File.WriteAllText(log, text.ToString()); inspection = inspection with { CompanionPaths = [log] };
            }
            inspection = kind switch
            {
                "md5" => inspection with { ExpectedImageMd5 = new string('0', 32) },
                "sha1" => inspection with { ExpectedImageSha1 = new string('0', 40) },
                "no-strong-hash" => inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null },
                "allocated" => inspection with { Entries = [new("file.bin", 22, 4096, null, null)] },
                "split-extent" => inspection with { Entries = [new("file.bin", 0, 4096, null, null,
                    Extents: [new(0, 2048, 1, false), new(23, 2048, 1, false)])] },
                "capture" => inspection with { DicExactMainInfoLbas = new HashSet<long> { 23 } },
                "raw-fault" => inspection with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { 23 } },
                _ => inspection
            };
            Assert.Null(await new DicUniformTailFillRecoveryService().TryRecoverAsync(inspection, image));
            Assert.Equal(baseline, File.ReadAllBytes(image)); Assert.Empty(Directory.GetFiles(root, "*.uniform-tail-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static SkeletonInspectionResult Inspection(string image, byte[] target) =>
        new(image, "", SkeletonImageKind.Raw2352, 2352, 0, 24,
            [new("file.bin", 0, 22 * 2048, null, null)], "", 0, 0, SkeletonSourceKind.DiscImageCreator,
            Crc32.Compute(target).ToString("x8"), Convert.ToHexString(MD5.HashData(target)), Convert.ToHexString(SHA1.HashData(target)));

    private static byte[] Image(int mode, byte fill = 0)
    {
        var image = new byte[24 * 2352];
        for (int lba = 0; lba < 24; lba++)
        {
            var frame = image.AsSpan(lba * 2352, 2352); CdRawSectorCodec.InitializeSector(frame, lba, (byte)mode);
            bool mode1 = mode == 1;
            if (!mode1) { frame[18] = 8; frame[22] = 8; }
            if (lba >= 22) frame.Slice(mode1 ? 16 : 24, 2048).Fill(fill);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(mode1 ? 2064 : 2072),
                CdRawSectorCodec.ComputeEdc(frame.Slice(mode1 ? 0 : 16, mode1 ? 2064 : 2056)));
            CdRawSectorCodec.GenerateEcc(frame, !mode1);
        }
        return image;
    }

    private sealed class Messages(List<string> values) : IProgress<string>
    {
        public void Report(string value) => values.Add(value);
    }
}
