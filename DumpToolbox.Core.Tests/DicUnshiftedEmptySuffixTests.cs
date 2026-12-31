using System.Buffers.Binary;
using System.Reflection;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicUnshiftedEmptySuffixTests
{
    public static IEnumerable<object[]> Cases() => new[] { "direct", "initial", "shared", "md5", "sha1", "crc", "no-strong", "live", "metadata", "main-capture", "partial-capture", "retained-partial", "zero-capture", "source-end", "source-gap", "source-form2", "source-missing", "mode1", "block", "unresolved", "no-edc", "bad-edc", "nonzero-empty", "directory-empty", "cancel" }.Select(s => new object[] { s });

    [Theory] [MemberData(nameof(Cases))]
    public async Task UnshiftedRecipeAndIndependentEmptySuffixRequireAllHashesAndPreserveEvidence(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-unshifted-empty-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int count = 83, eofLba = 80, emptyLba = 81, sourceLba = 56;
            bool mode1 = scenario == "mode1";
            void Frame(byte[] image, int lba, byte[] data)
            {
                var output = image.AsSpan(lba * 2352, 2352);
                if (mode1) SkeletonResurrectionService.BuildMode1Sector(lba, data, output);
                else SkeletonResurrectionService.BuildMode2Form1Sector(lba, data, 0, 0, 8, 0, output);
            }
            var bytes = new byte[count * 2352]; for (int n = 0; n < count; n++) Frame(bytes, n, new byte[2048]);
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd, 8); Encoding.ASCII.GetBytes("EASY CD CREATOR 4.2 (292)").CopyTo(pvd, 574);
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80), count); BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(84), count);
            BinaryPrimitives.WriteUInt16LittleEndian(pvd.AsSpan(128), 2048); BinaryPrimitives.WriteUInt16BigEndian(pvd.AsSpan(130), 2048);
            DicJolietPrimaryExtentTests.Record(pvd.AsSpan(156), scenario == "metadata" ? emptyLba : 24u, 2048, true, [0]); Frame(bytes, 16, pvd);
            var end = new byte[2048]; end[0] = 255; "CD001"u8.CopyTo(end.AsSpan(1)); end[6] = 1; Frame(bytes, 17, end);
            var sourceBytes = new byte[4096]; new Random(964).NextBytes(sourceBytes); Frame(bytes, sourceLba, sourceBytes[..2048]); Frame(bytes, sourceLba + 1, sourceBytes[2048..]);
            if (scenario == "source-form2") SkeletonResurrectionService.BuildMode2Form2Sector(sourceLba + 1, new byte[2324], 0, 0, 32, 0, bytes.AsSpan((sourceLba + 1) * 2352, 2352));
            var partial = new byte[2048]; Array.Fill(partial, (byte)71, 0, 64); Frame(bytes, eofLba, partial);
            var empty = new byte[2048]; if (scenario == "nonzero-empty") empty[30] = 4; Frame(bytes, emptyLba, empty);
            if (scenario == "bad-edc") bytes[emptyLba * 2352 + 2072] ^= 1;
            var expected = bytes.ToArray(); sourceBytes.AsSpan(64, 2048 - 64).CopyTo(partial.AsSpan(64)); Frame(expected, eofLba, partial);
            sourceBytes.AsSpan(4096 - 8, 8).CopyTo(empty.AsSpan(2040)); Frame(expected, emptyLba, empty);
            string image = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"), sourcePath = Path.Combine(root, "Source.dat");
            File.WriteAllBytes(image, bytes); File.WriteAllBytes(target, expected); File.WriteAllBytes(sourcePath, sourceBytes);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            long sourceLength = scenario == "source-end" ? 4090 : scenario == "source-gap" ? 2048 : 4096;
            var source = new SkeletonContentEntry("/source", sourceLba, sourceLength, null, null, RequiresSource: scenario == "source-missing");
            var entries = new List<SkeletonContentEntry> { source, new("/partial", eofLba, 64, null, null), new("/empty", emptyLba, 0, null, null, IsoFileFlags: scenario == "directory-empty" ? (byte)2 : (byte)0) };
            if (scenario == "live") entries.Add(new("/live", emptyLba, 2048, null, null));
            var inspection = new SkeletonInspectionResult(image, Path.Combine(root, "disc_volDesc.txt"), SkeletonImageKind.Raw2352, 2352, 0, count, entries, "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
            if (scenario == "md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
            if (scenario == "sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
            if (scenario == "crc") inspection = inspection with { ExpectedImageCrc32 = "00000000" };
            if (scenario == "no-strong") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (scenario == "main-capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { emptyLba } };
            if (scenario == "zero-capture") inspection = inspection with { DicExactZeroSectorLbas = new HashSet<long> { emptyLba } };
            if (scenario == "block") inspection = inspection with { DicBlockIndicatorLbas = new HashSet<long> { emptyLba } };
            if (scenario == "unresolved") inspection = inspection with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { emptyLba } };
            if (scenario == "no-edc") inspection = inspection with { NoEdcLbas = new HashSet<long> { emptyLba } };
            if (scenario is "partial-capture" or "retained-partial")
            {
                var frame = bytes.AsSpan(emptyLba * 2352, 2352).ToArray(); CdPregapScrambleService.ScrambleSectorInPlace(frame);
                int n = 24 + (scenario == "partial-capture" ? 2044 : 2040); var shifted = new byte[2352]; frame.AsSpan(0, n).CopyTo(shifted.AsSpan(2352 - n));
                var log = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"); DicJolietPrimaryExtentTests.Dump(log, emptyLba, shifted);
                string main = Path.Combine(root, "disc_mainInfo.txt"); File.WriteAllText(main, log.ToString()); inspection = inspection with { CompanionPaths = [main] };
            }
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            if (scenario != "source-missing") matches[source.Path] = new(source, sourcePath, "", false, "ordinary source", "Source.dat");
            var baseline = await new HashCalculationService().CalculateAsync(image, new()); bool success = scenario is "direct" or "initial" or "shared" or "retained-partial";
            if (scenario == "initial")
            {
                var method = typeof(SkeletonResurrectionService).GetMethod("TryEofSlackRulesAgainstExpectedHashes", BindingFlags.NonPublic | BindingFlags.Static)!;
                var rule = new EofSlackRule("test", "unshifted", "EASY CD CREATOR", "", "*", 24, "TEST", EofSlackApplyMode.HashTrial);
                method.Invoke(null, [inspection, matches, image, new[] { rule }, null, null, CancellationToken.None]);
            }
            else if (scenario == "shared") Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(inspection, new(image, 1, 0, bytes.Length), matches, root, new(false, 0, 0, 0, "fixed names", []), false, baseline));
            else if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DicEofSlackRecoveryService().TryRecoverAsync(inspection, matches, image, baseline, cancellationToken: new CancellationToken(true)));
            else Assert.Equal(success, await new DicEofSlackRecoveryService().TryRecoverAsync(inspection, matches, image, baseline) is not null);
            Assert.Equal(success ? expected : bytes, File.ReadAllBytes(image));
            Assert.Empty(Directory.GetFiles(root, "*.combined-eof-candidate")); Assert.Empty(Directory.GetFiles(root, "*.eof-hash-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
}
