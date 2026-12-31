using System.Text;
namespace DumpToolbox.Core.Tests;
public sealed class DicRawErrorRecoveryTests
{
    private static string Dump(long lba, byte[] bytes, bool skip = false, int length = 2352)
    {
        var text = new StringBuilder($"LBA[{lba}, test]: Invalid mode. {(skip ? "Skip descrambling" : "")}\n========== LBA[{lba}, test] Main Channel ==========\n");
        for (int p = 0; p < length; p += 16) text.AppendLine($"{p:X4}: {string.Join(" ", bytes.Skip(p).Take(Math.Min(16, length-p)).Select(b => b.ToString("X2")))} ");
        return text.ToString();
    }
    private static byte[] Frame()
    {
        var bytes = new byte[2352]; Array.Fill(bytes, (byte)255, 1, 10); bytes[13] = 2; bytes[15] = 1; bytes[100] = 37; return bytes;
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void DescramblingHonorsExplicitSkip(bool skip)
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] plain = Frame(), captured = (byte[])plain.Clone(); CdPregapScrambleService.ScrambleSectorInPlace(captured);
            File.WriteAllText(path, Dump(0, captured, skip));
            Assert.Equal(skip ? captured : plain, DicRawErrorRecoveryService.ReadCaptures(path)[0]);
        } finally { File.Delete(path); }
    }
    [Fact]
    public void IncompleteCaptureIsRejectedAndContextDoesNotLeak()
    {
        string path = Path.GetTempFileName();
        try
        {
            var captured = Frame(); CdPregapScrambleService.ScrambleSectorInPlace(captured);
            File.WriteAllText(path, Dump(1, captured, true, 2336) + Dump(0, captured));
            var result = DicRawErrorRecoveryService.ReadCaptures(path); Assert.Single(result); Assert.Equal(Frame(), result[0]);
        } finally { File.Delete(path); }
    }
    [Theory]
    [InlineData(false, false)] [InlineData(false, true)] [InlineData(true, false)] [InlineData(true, true)]
    public async Task RecoveryRequiresStrongHashAndPreservesOriginalOnFailure(bool qFault, bool wrongHash)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var original = Frame(); var target = (byte[])original.Clone();
            if (qFault) { target[2324] = 48; target[2325] = 185; } else target[100] = 91;
            string image = Path.Combine(root,"rebuilt.bin"), expected = Path.Combine(root,"target.bin"), log = Path.Combine(root,"disc_mainError.txt");
            File.WriteAllBytes(image, original); File.WriteAllBytes(expected, target); File.WriteAllText(log, qFault ? "" : Dump(0,target));
            var hashes = await new HashCalculationService().CalculateAsync(expected,new());
            var inspection = new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,1,[new("/file.dat",0,2048,null,null)],"",0,0,SkeletonSourceKind.DiscImageCreator)
            { CompanionPaths = [log], ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = wrongHash ? new string('0',32) : hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"], DicUnresolvedEccEdcMismatchLbas = qFault ? new HashSet<long>{0} : [] };
            var result = await new DicRawErrorRecoveryService().TryRecoverAsync(inspection,image);
            Assert.Equal(!wrongHash,result is not null); Assert.Equal(wrongHash ? original : target,File.ReadAllBytes(image)); Assert.Empty(Directory.GetFiles(root,"*.raw-error-candidate"));
        } finally { Directory.Delete(root,true); }
    }
    [Fact]
    public void SolverRejectsTargetOutsideInfluenceSpan()
    {
        uint[] vectors = Enumerable.Range(0,16).Select(n=>1u<<n).ToArray();
        Assert.True(DicRawErrorRecoveryService.Solve(vectors,0xA159,out uint mask)); Assert.Equal(0xA159u,mask);
        Assert.False(DicRawErrorRecoveryService.Solve(vectors,1u<<20,out _));
    }

    [Fact]
    public void CompleteRowsWithoutTrailingWhitespaceAreCaptured()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, string.Join('\n', Dump(0, Frame()).Split('\n').Select(line => line.TrimEnd())));
            Assert.Equal(Frame(), DicRawErrorRecoveryService.ReadCaptures(path)[0]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CapturePreviewCombinesWithIndependentMetadataWithoutChangingBaseline()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var first = Frame(); var second = Frame(); second[14] = 1;
            var expectedFirst = (byte[])first.Clone(); expectedFirst[120] = 88;
            var expectedSecond = (byte[])second.Clone(); expectedSecond[100] = 91;
            var original = first.Concat(second).ToArray(); var target = expectedFirst.Concat(expectedSecond).ToArray();
            string baseline = Path.Combine(root, "baseline.bin"), expected = Path.Combine(root, "expected.bin"), log = Path.Combine(root, "disc_mainError.txt");
            File.WriteAllBytes(baseline, original); File.WriteAllBytes(expected, target); File.WriteAllText(log, Dump(1, expectedSecond));
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = new SkeletonInspectionResult(baseline, "", SkeletonImageKind.Raw2352, 2352, 0, 2, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            { CompanionPaths = [log], ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"] };
            Assert.Null(await new DicRawErrorRecoveryService().TryRecoverAsync(inspection, baseline));
            var captures = DicRawErrorRecoveryService.PreviewCapturedSectorPatches(inspection, baseline);
            Assert.Single(captures); Assert.Equal(original, File.ReadAllBytes(baseline));
            Assert.True(DicCombinedMetadata.TryCombine([new ImageBytePatch(0, first, expectedFirst)], captures, out var combined));
            string candidate = Path.Combine(root, "candidate.bin");
            await new DicLogImportService().MaterializeJolietPreviewAsync(baseline, candidate, new(new(true, 0, 0, 0, "combined", []), combined));
            Assert.Equal(target, File.ReadAllBytes(candidate)); Assert.Equal(original, File.ReadAllBytes(baseline));
        }
        finally { Directory.Delete(root, true); }
    }
}
