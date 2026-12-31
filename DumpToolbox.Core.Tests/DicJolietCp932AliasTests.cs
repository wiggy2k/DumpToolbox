using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietCp932AliasTests
{
    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "md5-only")][InlineData(2, "sha1-only")]
    [InlineData(1, "crc")][InlineData(2, "crc")]
    [InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "no-strong")][InlineData(2, "no-strong")]
    [InlineData(1, "capture")][InlineData(2, "partial-capture")]
    [InlineData(1, "source-bytes")][InlineData(2, "source-time")]
    [InlineData(1, "missing")][InlineData(2, "extra")]
    [InlineData(1, "outside")][InlineData(2, "shared-owner")]
    [InlineData(1, "projection")][InlineData(2, "image-backed")]
    [InlineData(1, "header")][InlineData(2, "no-native")]
    [InlineData(1, "writer")][InlineData(2, "unupdated")]
    [InlineData(1, "size")][InlineData(2, "qfault")]
    public async Task OneClosedNamespaceCandidateRequiresNativeSourceAndAllHashes(int mode, string fault)
    {
        using var f = new DicJolietPadusOrderingRecoveryTests.Fixture(mode, cp932Aliases: true);
        await f.Prepare(); var inspection = f.Inspection; var current = f.Current;
        if (fault == "crc") inspection = inspection with { ExpectedImageCrc32 = "00000000" };
        if (fault == "md5") inspection = inspection with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "sha1") inspection = inspection with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "no-strong") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "md5-only") inspection = inspection with { ExpectedImageSha1 = null };
        if (fault == "sha1-only") inspection = inspection with { ExpectedImageMd5 = null };
        if (fault == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 32 } };
        if (fault == "partial-capture") f.CapturePartialMetadata(32);
        string key = f.Matches.Keys.First(k => f.Matches[k].SourceRelativePath == "A/安.txt");
        var m = f.Matches[key];
        if (fault == "source-bytes") { File.WriteAllBytes(m.SourcePath, [7, 8, 9]); File.SetLastWriteTimeUtc(m.SourcePath, f.Time.UtcDateTime); }
        if (fault == "source-time") File.SetLastWriteTimeUtc(m.SourcePath, f.Time.UtcDateTime.AddSeconds(1));
        if (fault == "missing") f.Matches.Remove(key);
        if (fault == "extra") File.WriteAllBytes(f.SourceFile("extra.bin"), [1]);
        if (fault == "outside") { string outside = Path.Combine(f.Root, "outside.txt"); File.Copy(m.SourcePath, outside); f.Matches[key] = m with { SourcePath = outside }; }
        if (fault == "shared-owner") { string other = f.Matches.Keys.First(k => k != key); f.Matches[other] = f.Matches[other] with { SourcePath = m.SourcePath }; }
        if (fault == "projection") { string renamed = f.SourceFile("A/安2.txt"); File.Move(m.SourcePath, renamed); f.Matches[key] = m with { SourcePath = renamed, SourceRelativePath = "A/安2.txt" }; }
        if (fault == "image-backed") f.Matches[key] = m with { SourceImageLba = 0 };
        if (fault == "header") f.MutateFrame(32, b => b[12] ^= 1);
        if (fault == "no-native") inspection = inspection with { CompanionPaths = [] };
        if (fault == "writer") f.ReplaceMarker("Other writer 3.00.05.726");
        if (fault == "unupdated") current = current with { Updated = false };
        if (fault == "size") inspection = inspection with { SectorCount = inspection.SectorCount + 1 };
        if (fault == "qfault") inspection = inspection with { DicMode2Form1QFaultLbas = new HashSet<long> { 32 } };
        byte[] before = File.ReadAllBytes(f.Image); var messages = new List<string>();
        var baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
        bool success = fault is "direct" or "shared" or "md5-only" or "sha1-only";
        if (fault == "shared")
        {
            bool? result = await new DicRebuildRecoveryService().TryRecoverAsync(inspection,
                new(f.Image, f.Matches.Count, 0, baseline.FileLength), f.Matches, f.Source, current, false, baseline, new Inline(messages.Add));
            Assert.True(result, string.Join(" | ", messages));
        }
        else
        {
            var result = await new DicJolietCp932AliasRecoveryService().TryRecoverAsync(inspection, f.Image,
                f.Matches, f.Source, current, baseline, new Inline(messages.Add));
            Assert.True(success == (result is not null), string.Join(" | ", messages));
        }
        if (success)
        {
            Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
            Assert.Contains(messages, s => s.StartsWith("JOLIET CP932 ALIASES:") && s.Contains("every supplied target hash match"));
        }
        else Assert.Equal(before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root, "*.poweriso-candidate"));
    }

    [Theory]
    [InlineData("安.txt", "安.txt", true)]
    [InlineData("親/安.txt", "親/安.txt", true)]
    [InlineData("OrangePocketVer1.10/安.txt", "ORANGE~1.10/安.txt", true)]
    [InlineData("安.txt", "愛.txt", false)]
    [InlineData("安2.txt", "安.txt", false)]
    [InlineData("OrangePocketVer1.11/安.txt", "ORANGE~1.10/安.txt", false)]
    [InlineData("😀/安.txt", "SHORT~1/安.txt", false)]
    [InlineData("../安.txt", "../安.txt", false)]
    [InlineData("×1.txt", "×1.txt", true)]
    [InlineData("×1123456789.txt", "×112345.txt", true)]
    [InlineData("÷1123456789.txt", "×112345.txt", false)]
    public void AliasProjectionUsesRawCp932BytesIncludingDirectoryExtensions(string source, string primary, bool expected)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        string native = Encoding.Latin1.GetString(cp.GetBytes(primary));
        Assert.Equal(expected, DicJolietNativeNamespace.Cp932AliasPathCloses(source, native, out bool witness));
        if (expected) Assert.True(witness);
    }
    private sealed class Inline(Action<string> report) : IProgress<string> { public void Report(string s) => report(s); }
}
