using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicLoggedSystemAreaRepetitionTests
{
    [Theory]
    [InlineData(1, "valid")]
    [InlineData(2, "valid")]
    [InlineData(1, "MD5")]
    [InlineData(1, "SHA-1")]
    [InlineData(1, "size")]
    [InlineData(1, "partial seed")]
    public async Task NormalRecoveryRequiresCompleteLoggedSeedAndEveryTargetHash(int mode, string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "logged-system-repeat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var seed = new byte[2048]; new Random(749).NextBytes(seed);
            string main = Path.Combine(root, "disc_mainInfo.txt"), image = Path.Combine(root, "image.bin"), target = Path.Combine(root, "target.bin");
            byte[] capture = Frame(1, seed, mode);
            CdPregapScrambleService.ScrambleSectorInPlace(capture);
            if (scenario == "partial seed")
            {
                var shifted = new byte[2352]; capture.AsSpan(0, 1352).CopyTo(shifted.AsSpan(1000)); capture = shifted;
            }
            var text = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n========== LBA[000001, 0x00001]: Main Channel ==========\n");
            for (int p = 0; p < capture.Length; p += 16)
                text.AppendLine($"{p:X4} : " + string.Join(" ", capture.Skip(p).Take(16).Select(b => b.ToString("X2"))));
            File.WriteAllText(main, text.ToString());
            var baseline = Enumerable.Range(0, 16).Select(l => Frame(l, l == 1 ? seed : new byte[2048], mode)).SelectMany(b => b).ToArray();
            var expected = Enumerable.Range(0, 16).Select(l => Frame(l, l == 0 ? new byte[2048] : seed, mode)).SelectMany(b => b).ToArray();
            File.WriteAllBytes(image, baseline); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = Inspection() with
            {
                CompanionPaths = [main], DicExactZeroSectorLbas = new HashSet<long> { 0 },
                ExpectedImageCrc32 = hashes.Hashes["CRC32"],
                ExpectedImageMd5 = scenario == "MD5" ? new string('0', 32) : hashes.Hashes["MD5"],
                ExpectedImageSha1 = scenario == "SHA-1" ? new string('0', 40) : hashes.Hashes["SHA-1"],
                SectorCount = scenario == "size" ? 17 : 16
            };
            var result = await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(inspection, image);
            if (scenario == "valid")
            {
                Assert.NotNull(result); Assert.Equal("repeat logged sector 1", result.Pattern);
                Assert.Equal(14, result.ChangedSectors); Assert.Equal(expected, File.ReadAllBytes(image));
            }
            else { Assert.Null(result); Assert.Equal(baseline, File.ReadAllBytes(image)); }
            Assert.Empty(Directory.GetFiles(root, "*.system-area-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("partial capture")]
    [InlineData("raw capture")]
    [InlineData("main capture")]
    [InlineData("exact zero")]
    [InlineData("fill55")]
    [InlineData("unresolved fault")]
    [InlineData("file extent")]
    [InlineData("segmented file")]
    [InlineData("existing bytes")]
    public void CapturedOrOccupiedSectorsAreNeverChanged(string reason)
    {
        var frames = Enumerable.Range(0, 16).Select(l => Frame(l, new byte[2048], 1)).ToArray();
        var seed = Enumerable.Repeat((byte)73, 2048).ToArray();
        var evidence = new Dictionary<long, (byte[] Data, bool[] Known)> { [1] = (seed, Enumerable.Repeat(true, 2048).ToArray()) };
        var inspection = Inspection();
        switch (reason)
        {
            case "partial capture": var mask = new bool[2048]; mask[104] = true; evidence[7] = (new byte[2048], mask); break;
            case "raw capture": inspection = inspection with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [7] = [] } }; break;
            case "main capture": inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 7 } }; break;
            case "exact zero": inspection = inspection with { DicExactZeroSectorLbas = new HashSet<long> { 7 } }; break;
            case "fill55": inspection = inspection with { DicLoggedFill55ExceptHeaderLbas = new HashSet<long> { 7 } }; break;
            case "unresolved fault": inspection = inspection with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { 7 } }; break;
            case "file extent": inspection = inspection with { Entries = [new("/file", 7, 2048, null, null)] }; break;
            case "segmented file": inspection = inspection with { Entries = [new("/file", 22, 4096, null, null, Extents: [new(7, 2048, 1, false), new(22, 2048, 1, false)])] }; break;
            case "existing bytes": frames[7][100] = 91; break;
        }
        var candidate = Assert.Single(DicLoggedSystemAreaRepetition.Preview(inspection, frames, evidence));
        Assert.DoesNotContain(candidate.Patches, p => p.Offset == 7 * 2352L);
        Assert.Contains(candidate.Patches, p => p.Offset == 8 * 2352L);
    }

    [Fact]
    public void AlternatingLoggedSeedsKeepIndependentSectorHeaders()
    {
        var frames = Enumerable.Range(0, 16).Select(l => Frame(l, new byte[2048], 2)).ToArray();
        var evidence = new Dictionary<long, (byte[] Data, bool[] Known)>
        {
            [0] = (Enumerable.Repeat((byte)11, 2048).ToArray(), Enumerable.Repeat(true, 2048).ToArray()),
            [1] = (Enumerable.Repeat((byte)22, 2048).ToArray(), Enumerable.Repeat(true, 2048).ToArray())
        };
        var candidate = DicLoggedSystemAreaRepetition.Preview(Inspection(), frames, evidence).Single(p => p.Pattern.StartsWith("alternate"));
        foreach (var patch in candidate.Patches)
        {
            int lba = (int)(patch.Offset / 2352);
            Assert.Equal(Frame(lba, evidence[lba % 2].Data, 2), patch.Replacement);
        }
        Assert.Empty(DicLoggedSystemAreaRepetition.Preview(Inspection() with { BaseLba = 100 }, frames, evidence));
    }

    private static SkeletonInspectionResult Inspection() => new("", "", SkeletonImageKind.Raw2352, 2352, 0, 16, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
    private static byte[] Frame(int lba, byte[] payload, int mode)
    {
        var frame = new byte[2352];
        if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payload, frame);
        else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 9, (byte)lba, 8, 0, frame);
        return frame;
    }
}
