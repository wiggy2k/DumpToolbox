using System.Buffers.Binary;
using System.Reflection;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicNativeEofScopeTests
{
    public static IEnumerable<object[]> Cases() => new[] { "direct", "initial", "shared", "physical-label", "canonical-address", "full-capture", "partial-capture", "unfiltered-fallback", "md5", "sha1", "crc", "kind", "no-witness", "witness-bytes", "nonzero-slack", "bad-ecc", "overlap" }.Select(s => new object[] { s });

    [Theory] [MemberData(nameof(Cases))]
    public async Task NativeZeroXaScopePreservesCurrentTailsAndRetainsHashVerifiedFallback(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-native-eof-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int count = 83; int headerAddress = scenario == "canonical-address" ? 81 : 78;
            var bytes = new byte[count * 2352]; for (int n = 0; n < count; n++) Frame(bytes, n, n, new byte[2048], 8);
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd, 8); Encoding.ASCII.GetBytes("EASY CD CREATOR 4.2 (292)").CopyTo(pvd, 574);
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80), count); BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(84), count);
            Frame(bytes, 16, 16, pvd, 8); var sourceBytes = new byte[4096]; new Random(845).NextBytes(sourceBytes);
            Frame(bytes, 56, 56, sourceBytes[..2048], 8); Frame(bytes, 57, 57, sourceBytes[2048..], 8);
            var data = new byte[2048]; Array.Fill(data, (byte)71, 0, 64); Frame(bytes, 80, 80, data, 8);
            var padded = new byte[2048]; Array.Fill(padded, (byte)99, 0, 96); if (scenario == "nonzero-slack") padded[200] = 5; Frame(bytes, 81, headerAddress, padded, 0);
            if (scenario == "bad-ecc") bytes[81 * 2352 + 2076] ^= 1;
            var expected = bytes.ToArray(); sourceBytes.AsSpan(64, 2048 - 64).CopyTo(data.AsSpan(64)); Frame(expected, 80, 80, data, 8);
            if (scenario == "unfiltered-fallback") { sourceBytes.AsSpan(2048 + 96, 2048 - 96).CopyTo(padded.AsSpan(96)); Frame(expected, 81, headerAddress, padded, 0); }
            string image = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"), log = Path.Combine(root, "disc_EccEdc.txt"), sourcePath = Path.Combine(root, "Source.dat");
            File.WriteAllBytes(image, bytes); File.WriteAllBytes(target, expected); File.WriteAllBytes(sourcePath, sourceBytes);
            var source = new SkeletonContentEntry("/source", 56, 4096, null, null);
            var entries = new List<SkeletonContentEntry> { source, new("/data", 80, 64, null, null), new("/padded", 81, 96, null, null) };
            if (scenario == "overlap") entries.Add(new("/live", 81, 2048, null, null));
            WriteLog(log, count, headerAddress, scenario == "physical-label"); var witness = Witness(log, entries, count); Assert.Single(witness);
            var h = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(image, Path.Combine(root, "disc_volDesc.txt"), SkeletonImageKind.Raw2352, 2352, 0, count, entries, "", 1, 0, SkeletonSourceKind.DiscImageCreator, h.Hashes["CRC32"], h.Hashes["MD5"], h.Hashes["SHA-1"]) { DicNativeZeroXaEofHeaders = witness };
            if (scenario == "md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
            if (scenario == "sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
            if (scenario == "crc") inspection = inspection with { ExpectedImageCrc32 = "00000000" };
            if (scenario == "kind") inspection = inspection with { SourceKind = SkeletonSourceKind.Redumper };
            if (scenario == "no-witness") inspection = inspection with { DicNativeZeroXaEofHeaders = new Dictionary<long, byte[]>() };
            if (scenario == "witness-bytes") { var copy = witness.ToDictionary(p => p.Key, p => p.Value.ToArray()); copy[81][12] ^= 1; inspection = inspection with { DicNativeZeroXaEofHeaders = copy }; }
            if (scenario == "full-capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 81 } };
            if (scenario == "partial-capture")
            {
                var frame = bytes.AsSpan(81 * 2352, 2352).ToArray(); CdPregapScrambleService.ScrambleSectorInPlace(frame); const int n = 24 + 2044;
                var shifted = new byte[2352]; frame.AsSpan(0, n).CopyTo(shifted.AsSpan(2352 - n)); var text = new StringBuilder("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"); DicJolietPrimaryExtentTests.Dump(text, 81, shifted);
                string main = Path.Combine(root, "disc_mainInfo.txt"); File.WriteAllText(main, text.ToString()); inspection = inspection with { CompanionPaths = [main] };
            }
            var matches = new Dictionary<string, SkeletonSourceMatch> { [source.Path] = new(source, sourcePath, "", false, "ordinary file", "Source.dat") };
            var baseline = await new HashCalculationService().CalculateAsync(image, new()); bool success = scenario is "direct" or "initial" or "shared" or "physical-label" or "canonical-address" or "full-capture" or "partial-capture" or "unfiltered-fallback";
            if (scenario == "initial")
            {
                var method = typeof(SkeletonResurrectionService).GetMethod("TryEofSlackRulesAgainstExpectedHashes", BindingFlags.NonPublic | BindingFlags.Static)!;
                var rule = new EofSlackRule("test", "unshifted", "EASY CD CREATOR", "", "*", 24, "TEST", EofSlackApplyMode.HashTrial);
                method.Invoke(null, [inspection, matches, image, new[] { rule }, null, null, CancellationToken.None]);
            }
            else if (scenario == "shared") Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(inspection, new(image, 1, 0, bytes.Length), matches, root, new(false, 0, 0, 0, "fixed names", []), false, baseline));
            else Assert.Equal(success, await new DicEofSlackRecoveryService().TryRecoverAsync(inspection, matches, image, baseline) is not null);
            Assert.Equal(success ? expected : bytes, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(root, true); }
    }

    public static IEnumerable<object[]> WitnessCases() => new[] { "valid-derived", "valid-physical", "file", "channel", "submode", "coding", "msf", "label", "bad-bcd", "zero-msf", "form2", "no-edc", "block", "error", "copy-conflict", "truncated", "malformed", "empty", "directory", "multi", "span", "outside" }.Select(s => new object[] { s });

    [Theory] [MemberData(nameof(WitnessCases))]
    public void NativeWitnessRequiresCompleteExplicitRowsAndConsistentLabelsAndHeaders(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string log = Path.Combine(root, "disc_EccEdc.txt"); WriteLog(log, 83, 78, scenario == "valid-physical"); var rows = File.ReadAllLines(log); var e = new SkeletonContentEntry("/padded", 81, 96, null, null);
            if (scenario == "file") rows[81] = rows[81].Replace("FileNum[00]", "FileNum[]");
            if (scenario == "channel") rows[81] = rows[81].Replace("ChannelNum[00]", "ChannelNum[]");
            if (scenario == "submode") rows[81] = rows[81].Replace("Submode[00]", "Submode[]");
            if (scenario == "coding") rows[81] = rows[81].Replace("CodingInfo[00]", "CodingInfo[]");
            if (scenario == "msf") rows[81] = System.Text.RegularExpressions.Regex.Replace(rows[81], @"MSF\[[^\]]+\]", "MSF[]");
            if (scenario == "label") rows[81] = rows[81].Replace("LBA[000078,", "LBA[000079,");
            if (scenario == "bad-bcd") rows[81] = System.Text.RegularExpressions.Regex.Replace(rows[81], @"MSF\[[^\]]+\]", "MSF[00:99:99]");
            if (scenario == "zero-msf") rows[81] = System.Text.RegularExpressions.Regex.Replace(rows[81], @"MSF\[[^\]]+\]", "MSF[00:00:00]");
            if (scenario == "form2") rows[81] = rows[81].Replace("mode 2 form 1", "mode 2 form 2").Replace("Submode[00]", "Submode[20]");
            if (scenario == "no-edc") rows[81] = rows[81].Replace("mode 2 form 1", "mode 2 no edc");
            if (scenario == "block") rows[81] = rows[81].Replace("mode 2 form 1", "mode 2 with Block Indicators");
            if (scenario == "error") rows[81] += " User data vs. ecc/edc doesn't match";
            if (scenario == "copy-conflict") rows[81] += " Subheader isn't same (incomplete conflicting copy bytes)";
            if (scenario == "truncated") rows = rows[..^1];
            if (scenario == "malformed") rows[10] = "LBA[broken sector row";
            if (scenario == "empty") e = e with { DataLength = 0 };
            if (scenario == "directory") e = e with { IsoFileFlags = 2 };
            if (scenario == "multi") e = e with { Extents = [new(81, 48, 1, false), new(82, 48, 1, false)] };
            if (scenario == "span") e = e with { PhysicalSectorCount = 2 };
            if (scenario == "outside") e = e with { ExtentLba = 83 };
            File.WriteAllLines(log, rows); var witness = Witness(log, [e], 83);
            Assert.Equal(scenario is "valid-derived" or "valid-physical" ? 1 : 0, witness.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory] [InlineData(4096, 4096)] [InlineData(4097, 0)]
    public void NativeSnapshotHasABoundedNumberOfDistinctFileEnds(int entries, int expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string log = Path.Combine(root, "disc_EccEdc.txt"); WriteLog(log, 5000, 81, false, allZeroXa: true);
            var files = Enumerable.Range(0, entries).Select(n => new SkeletonContentEntry("/" + n, (uint)n, 1, null, null)).ToArray();
            Assert.Equal(expected, Witness(log, files, 5000).Count);
        }
        finally { Directory.Delete(root, true); }
    }

    private static IReadOnlyDictionary<long, byte[]> Witness(string log, IReadOnlyList<SkeletonContentEntry> entries, long count)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic; var type = typeof(DicLogImportService);
        var parsed = type.GetMethod("ParseEccEdc", flags)!.Invoke(null, [log, CancellationToken.None]);
        return (IReadOnlyDictionary<long, byte[]>)type.GetMethod("BuildNativeZeroXaEofHeaders", flags)!.Invoke(null, [parsed, entries, count])!;
    }
    private static void Frame(byte[] image, int physical, int address, byte[] payload, byte submode) => SkeletonResurrectionService.BuildMode2Form1Sector(address, payload, 0, 0, submode, 0, image.AsSpan(physical * 2352, 2352));
    private static void WriteLog(string path, int count, int eofAddress, bool physicalLabel, bool allZeroXa = false)
    {
        var text = new StringBuilder(); for (int n = 0; n < count; n++)
        {
            int address = n == 81 ? eofAddress : n, label = n == 81 && physicalLabel ? n : address; var frame = new byte[2352]; SkeletonResurrectionService.BuildMode2Form1Sector(address, new byte[2048], 0, 0, 0, 0, frame);
            text.Append($"LBA[{label:D6}, 0x{label:x5}], MSF[{frame[12]:X2}:{frame[13]:X2}:{frame[14]:X2}], mode 2 form 1, SubHeader[1](FileNum[00]), [2](ChannelNum[00]), [3](Submode[{(allZeroXa || n == 81 ? 0 : 8):X2}])[NoEOF, Form 1], [4](CodingInfo[00])[]\n");
        }
        File.WriteAllText(path, text.ToString());
    }
}
