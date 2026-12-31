using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicPpsReadHistoryRecoveryTests
{
    [Theory]
    [InlineData("ordinary", 0x5ab1, 7)]
    [InlineData("ordinary", 0xcf39, 11)]
    [InlineData("history-only", 0x5ab1, 7)]
    [InlineData("existing-eof-capture", 0x5ab1, 7)]
    [InlineData("existing-prefix-capture", 0x5ab1, 7)]
    [InlineData("crc", 0x5ab1, 7)][InlineData("md5", 0x5ab1, 7)][InlineData("sha1", 0x5ab1, 7)]
    [InlineData("no-strong", 0x5ab1, 7)][InlineData("wrong-writer", 0x5ab1, 7)]
    [InlineData("size", 0x5ab1, 7)][InlineData("missing-source", 0x5ab1, 7)]
    [InlineData("wrong-length", 0x5ab1, 7)][InlineData("image-source", 0x5ab1, 7)]
    [InlineData("generated-source", 0x5ab1, 7)][InlineData("padded-source", 0x5ab1, 7)]
    [InlineData("mismatched-entry", 0x5ab1, 7)][InlineData("fragmented", 0x5ab1, 7)]
    [InlineData("shared", 0x5ab1, 7)][InlineData("xa-source", 0x5ab1, 7)]
    [InlineData("mode2", 0x5ab1, 7)][InlineData("other-source", 0x5ab1, 7)]
    [InlineData("nonzero-base", 0x5ab1, 7)][InlineData("nonzero-prefix", 0x5ab1, 7)]
    [InlineData("eof-capture", 0x5ab1, 7)][InlineData("prefix-capture", 0x5ab1, 7)]
    [InlineData("eof-error", 0x5ab1, 7)][InlineData("prefix-error", 0x5ab1, 7)]
    [InlineData("live-byte", 0x5ab1, 7)][InlineData("directory-fill", 0x5ab1, 7)]
    [InlineData("cancelled", 0x5ab1, 7)]
    public async Task WriterSelectedHistoryAndUnknownWordAreAcceptedOnlyWithEveryHash(string scenario, int word, int start)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-pps-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int block = 61440;
            int[] lengths = [2 * block + 123, 97, 5000, block, 333, 2 * block + 507];
            var random = new Random(27531);
            var data = lengths.Select(n => { var b = new byte[n]; random.NextBytes(b); return b; }).ToArray();
            var entries = new List<SkeletonContentEntry> { new("/", 20, 2048, null, null, IsoFileFlags: 2) };
            var matches = new Dictionary<string, SkeletonSourceMatch>(); uint nextLba = 24;
            foreach (int n in Enumerable.Range(0, lengths.Length))
            {
                var entry = new SkeletonContentEntry($"/file{n}.dat", nextLba, lengths[n], null, null, RequiresSource: true);
                string source = Path.Combine(root, $"file{n}.dat"); File.WriteAllBytes(source, data[n]);
                entries.Add(entry); matches[entry.Path] = new(entry, source, "", false);
                nextLba += (uint)((lengths[n] + 2047) / 2048);
            }
            var files = entries.Skip(1).ToArray(); int count = (int)nextLba + 1;
            var before = new byte[count * 2352];
            for (int n = 0; n < count; n++) Frame(before, n, new byte[2048]);
            var pvd = new byte[2048]; pvd[0] = pvd[6] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1));
            Encoding.ASCII.GetBytes(scenario == "wrong-writer" ? "OTHER WRITER" :
                "SET IN ISO 9660 USING P.P.S. - P(ERSONAL) P(REMASTERING) S(YSTEM) - REL. 3.00 - COPYRIGHT (C) 1993 ALEA SISTEMI").CopyTo(pvd, 446);
            Frame(before, 16, pvd);
            var terminator = new byte[2048]; terminator[0] = 255; terminator[6] = 1; "CD001"u8.CopyTo(terminator.AsSpan(1)); Frame(before, 17, terminator);
            for (int n = 0; n < data.Length; n++)
                for (int p = 0; p < data[n].Length; p += 2048)
                {
                    var payload = new byte[2048]; data[n].AsSpan(p, Math.Min(2048, data[n].Length - p)).CopyTo(payload);
                    Frame(before, files[n].ExtentLba + p / 2048, payload);
                }
            var target = before.ToArray();
            void Suffix(int file, int destination, int source, int offset, int length)
                => data[source].AsSpan(offset, length).CopyTo(target.AsSpan((int)(files[file].ExtentLba + lengths[file] / 2048) * 2352 + 16 + destination, length));
            Suffix(0, 123, 0, block + 123, 2048 - 123);
            Suffix(1, 97, 0, 2 * block + 97, 123 - 97);
            Suffix(1, 123, 0, block + 123, 2048 - 123);
            Suffix(2, 904, 0, block + 5000, 2048 - 904);
            Suffix(4, 333, 3, 333, 2048 - 333);
            Suffix(5, 507, 5, block + 507, 2048 - 507);
            foreach (int n in new[] { 0, 1, 2, 4, 5 }) Protect(target, files[n].ExtentLba + lengths[n] / 2048);
            if (scenario != "history-only")
                foreach (int n in Enumerable.Range(start, 24 - start).Where(n => n is not (16 or 17 or 20)))
                {
                    for (int k = 0; k < 2048; k += 2) { target[n * 2352 + 16 + k] = (byte)(word >> 8); target[n * 2352 + 17 + k] = (byte)word; }
                    Protect(target, n);
                }
            if (scenario == "live-byte") { target[(int)files[0].ExtentLba * 2352 + 18] ^= 4; Protect(target, files[0].ExtentLba); }
            if (scenario == "directory-fill") { target[20 * 2352 + 16] = 3; Protect(target, 20); }
            long eofLba = files[1].ExtentLba;
            if (scenario == "existing-eof-capture") target.AsSpan((int)eofLba * 2352, 2352).CopyTo(before.AsSpan((int)eofLba * 2352));
            if (scenario == "existing-prefix-capture") target.AsSpan(18 * 2352, 2352).CopyTo(before.AsSpan(18 * 2352));
            if (scenario == "nonzero-prefix") { before[18 * 2352 + 16] = 2; Protect(before, 18); }
            if (scenario == "mode2") SkeletonResurrectionService.BuildMode2Form1Sector(eofLba, new byte[2048], 0, 0, 8, 0, before.AsSpan((int)eofLba * 2352, 2352));
            var i = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352, 2352, 0, count,
                entries, "", files.Length, 0, SkeletonSourceKind.DiscImageCreator,
                Crc32.Compute(target).ToString("x8"), Convert.ToHexString(MD5.HashData(target)), Convert.ToHexString(SHA1.HashData(target)),
                DicExactMainInfoLbas: new HashSet<long>(Enumerable.Range(0, 3).Select(n => (long)n)));
            if (scenario == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
            if (scenario == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
            if (scenario == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
            if (scenario == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (scenario == "other-source") i = i with { SourceKind = SkeletonSourceKind.Redumper };
            if (scenario == "nonzero-base") i = i with { BaseLba = 150 };
            if (scenario is "eof-capture" or "existing-eof-capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 0, 1, 2, eofLba } };
            if (scenario is "prefix-capture" or "existing-prefix-capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 0, 1, 2, 18 } };
            if (scenario == "eof-error") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { eofLba } };
            if (scenario == "prefix-error") i = i with { DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { 18 } };
            var first = matches[files[0].Path];
            if (scenario == "missing-source") matches.Remove(files[0].Path);
            if (scenario == "wrong-length") File.WriteAllBytes(first.SourcePath, data[0][..^1]);
            if (scenario == "image-source") matches[files[0].Path] = first with { SourceImageLba = 0 };
            if (scenario == "generated-source") matches[files[0].Path] = first with { GeneratedPayload = data[0] };
            if (scenario == "padded-source") matches[files[0].Path] = first with { SourceZeroPaddingBytes = 1 };
            if (scenario == "mismatched-entry") matches[files[0].Path] = first with { Entry = first.Entry with { ExtentLba = 23 } };
            if (scenario == "xa-source") matches[files[0].Path] = first with { IsXa = true };
            if (scenario == "fragmented") i = i with { Entries = entries.Select(e => e == files[0] ? e with { Extents = [new(e.ExtentLba, 2048, 1, false), new(e.ExtentLba + 1, e.DataLength - 2048, 60, false)] } : e).ToArray() };
            if (scenario == "shared") i = i with { Entries = entries.Concat([files[0] with { Path = "/shared.dat" }]).ToArray() };
            if (scenario == "size") before = before.Concat(new byte[2352]).ToArray();
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, before);
            i = i with { SkeletonPath = path };
            var baseline = await new HashCalculationService().CalculateAsync(path, new());
            var service = new DicPpsReadHistoryRecoveryService();
            if (scenario == "cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(i, matches, path, baseline, cancellationToken: new(true)));
            else
            {
                var result = await service.TryRecoverAsync(i, matches, path, baseline);
                bool accepted = scenario is "ordinary" or "history-only" or "existing-eof-capture" or "existing-prefix-capture";
                Assert.Equal(accepted, result is not null);
                Assert.Equal(accepted ? target : before, File.ReadAllBytes(path));
            }
            Assert.Empty(Directory.GetFiles(root, "*.poweriso-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Frame(byte[] image, long lba, byte[] payload)
        => SkeletonResurrectionService.BuildMode1Sector(lba, payload, image.AsSpan((int)lba * 2352, 2352));
    private static void Protect(byte[] image, long lba)
        => SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan((int)lba * 2352, 2352));
}
