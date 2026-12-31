using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public class DicJolietPathTableTerminatorRecoveryTests
{
    [Theory]
    [InlineData("AL-MPS-A", "v1.0 / 030598", true)]
    [InlineData("AL-MPS-A", "v2.3.1 / 010101", true)]
    [InlineData("other", "v1.0 / 030598", false)]
    [InlineData("AL-MPS-A", "other", false)]
    public void AuthoringRequiresBothLoggedIdentifiers(string system, string app, bool expected) =>
        Assert.Equal(expected, DicJolietPathTableTerminatorRecoveryService.MatchesIdentity(system, app));

    [Theory]
    [InlineData("shared")]
    [InlineData("md5")]
    [InlineData("sha1")]
    [InlineData("capture")]
    [InlineData("missing")]
    [InlineData("identity")]
    [InlineData("noexact")]
    [InlineData("nocase")]
    [InlineData("partial")]
    [InlineData("size")]
    [InlineData("policy")]
    [InlineData("nohash")]
    public async Task JointPublicMetadataControlsRequireAllHashesAndPreserveBaseline(string condition)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "output.bin"), sources = Path.Combine(root, "sources"), target = Path.Combine(root, "target.bin");
            Directory.CreateDirectory(sources);
            var payloads = Enumerable.Range(0, 128).Select(_ => new byte[2048]).ToArray();
            Descriptor(payloads[16], 1, 28, 2048, 20, 22, 30); Descriptor(payloads[17], 2, 29, 4096, 24, 26, 30);
            payloads[18][0] = 255; "CD001"u8.CopyTo(payloads[18].AsSpan(1)); payloads[18][6] = 1;
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            var rootFiles = Enumerable.Range(0, 34).Select(n => $"F{n:000}.BIN").Concat([new string('Y', 13) + ".BIN", "z-last.bin"]).ToArray();
            uint next = 40;
            void AddFile(string relative)
            {
                string source = Path.Combine(sources, relative.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                byte[] data = [(byte)next, 2, 3, 4]; File.WriteAllBytes(source, data); data.CopyTo(payloads[next], 0);
                var entry = new SkeletonContentEntry("/" + relative.ToUpperInvariant(), next++, 4, null, null, RequiresSource: true,
                    RecordingTime: new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero)); entries.Add(entry);
                matches[entry.Path] = new(entry, source, "", false, "Joliet path -> DIC primary ISO9660 record + exact size", relative);
            }
            foreach (var name in rootFiles) AddFile(name); AddFile("Z/anchor.bin"); AddFile("a/anchor.bin");
            foreach (int lba in new[] { 28, 29, 31, 32, 33, 34 })
            {
                bool supplementary = lba is 29 or 32 or 34; uint parent = lba is 28 or 29 ? (uint)lba : supplementary ? 29u : 28u;
                int pos = Record(payloads[lba], (uint)lba, lba == 29 ? 4096u : 2048u, 2, [0]);
                pos += Record(payloads[lba].AsSpan(pos), parent, lba == 29 || parent == 29 ? 4096u : 2048u, 2, [1]);
                if (supplementary) continue;
                if (lba == 28)
                {
                    pos += Record(payloads[lba].AsSpan(pos), 31, 2048, 2, "Z"u8.ToArray());
                    pos += Record(payloads[lba].AsSpan(pos), 33, 2048, 2, "A"u8.ToArray());
                    foreach (var entry in entries.Take(rootFiles.Length)) pos += Record(payloads[lba].AsSpan(pos), (uint)entry.ExtentLba, 4, 0, Encoding.ASCII.GetBytes(entry.Path[1..]));
                }
                else
                {
                    var entry = entries[lba == 31 ? ^2 : ^1]; Record(payloads[lba].AsSpan(pos), (uint)entry.ExtentLba, 4, 0, "ANCHOR.BIN"u8.ToArray());
                }
            }
            foreach (int lba in new[] { 20, 22, 24, 26 })
            {
                bool be = lba is 22 or 26, supplementary = lba >= 24; int pos = 0;
                pos += Table(payloads[lba], supplementary ? 29u : 28u, 1, [0], be);
                pos += Table(payloads[lba].AsSpan(pos), supplementary ? 32u : 31u, 1, supplementary ? Encoding.BigEndianUnicode.GetBytes("Z") : "Z"u8.ToArray(), be);
                Table(payloads[lba].AsSpan(pos), supplementary ? 34u : 33u, 1, supplementary ? Encoding.BigEndianUnicode.GetBytes("a") : "A"u8.ToArray(), be);
            }
            // A separate exact capture must survive copy/materialization unchanged.
            var image = new byte[128 * 2352]; for (int n = 0; n < 128; n++) SkeletonResurrectionService.BuildMode1Sector(n, payloads[n], image.AsSpan(n * 2352, 2352));
            image[110 * 2352 + 14] ^= 1; File.WriteAllBytes(path, image);
            string log = Path.Combine(root, "disc_volDesc.txt"); File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 128\n");
            var inspection = new SkeletonInspectionResult(path, log, SkeletonImageKind.Raw2352, 2352, 0, 128, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator)
                { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [110] = image.AsSpan(110 * 2352, 2352).ToArray() } };
            var current = new DicJolietNameUpdateResult(true, entries.Count, 0, entries.Count, "ordinary sources", [])
                { RecordOrdering = JolietRecordOrdering.CaseSensitiveUcs2Identifier, PathTableOrdering = JolietPathTableOrdering.CaseSensitiveUcs2Identifier };
            var importer = new DicLogImportService();
            JolietNamingVariation Variation(bool fold, bool reserve) => new(current.RecordOrdering.Value,
                fold ? JolietPathTableOrdering.CaseInsensitiveUcs2Identifier : current.PathTableOrdering.Value,
                true, JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: reserve);
            var initial = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources, false, Variation(false, false));
            Assert.True(initial.Update.Updated); Assert.NotEmpty(initial.Patches);
            foreach (var patch in initial.Patches) patch.Replacement.CopyTo(image, (int)patch.Offset); File.WriteAllBytes(path, image);
            Assert.True(DicJolietPathTableTerminatorRecoveryService.TryObserve(path, 128, out bool versions)); Assert.True(versions);
            var joint = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources, false, Variation(true, true));
            await importer.MaterializeJolietPreviewAsync(path, target, joint);
            var wanted = await new HashCalculationService().CalculateAsync(target, new()); var baseline = await new HashCalculationService().CalculateAsync(path, new());
            foreach (var independent in new[] { Variation(true, false), Variation(false, true) })
            {
                var preview = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources, false, independent);
                Assert.NotEqual(Convert.ToUInt32(wanted.Hashes["CRC32"], 16), new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16)).Calculate(preview.Patches));
            }
            inspection = inspection with { ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = condition == "md5" ? new string('0', 32) : wanted.Hashes["MD5"],
                ExpectedImageSha1 = condition == "sha1" ? new string('0', 40) : wanted.Hashes["SHA-1"] };
            if (condition == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 29 } };
            if (condition == "missing") matches.Remove(entries[0].Path);
            if (condition == "identity") { image.AsSpan(16 * 2352 + 16 + 8, 32).Fill(32); File.WriteAllBytes(path, image); }
            if (condition == "noexact")
            {
                int p = 29 * 2352 + 16, end = p + 2048;
                while (p + image[p] < end) p += image[p];
                image.AsSpan(p, end - p).Clear(); File.WriteAllBytes(path, image);
                Assert.False(DicJolietPathTableTerminatorRecoveryService.TryObserve(path, 128, out _));
            }
            if (condition == "nocase")
            {
                // Valid ordinal sibling ordering with no casefold inversion supplies no joint-policy evidence.
                Encoding.BigEndianUnicode.GetBytes("A").CopyTo(image, 24 * 2352 + 16 + 18);
                Encoding.BigEndianUnicode.GetBytes("Z").CopyTo(image, 24 * 2352 + 16 + 28); File.WriteAllBytes(path, image);
                Assert.False(DicJolietPathTableTerminatorRecoveryService.TryObserve(path, 128, out _));
            }
            if (condition == "partial")
            {
                var patch = joint.Patches.First(p => p.Offset == 29 * 2352);
                var data = new byte[2048]; var known = new bool[2048];
                int changed = Enumerable.Range(0, 2048).First(n => patch.Original[16 + n] != patch.Replacement[16 + n]);
                data[changed] = patch.Original[16 + changed]; known[changed] = true;
                var partial = new Dictionary<long, (byte[] Data, bool[] Known)> { [29] = (data, known) };
                Assert.True(DicPrassiCdRepRecoveryService.Protected(inspection, patch, partial));
                return;
            }
            if (condition == "size") inspection = inspection with { SectorCount = 127 };
            if (condition == "policy") current = current with { PathTableOrdering = JolietPathTableOrdering.CaseInsensitiveUcs2Identifier };
            if (condition == "nohash") inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            var messages = new List<string>(); var progress = new ImmediateProgress(messages);
            bool accepted = condition == "shared"
                ? await new DicRebuildRecoveryService().TryRecoverAsync(inspection, new(path, entries.Count, 0, image.Length), matches, sources, current, false, baseline, progress) == true
                : await new DicJolietPathTableTerminatorRecoveryService().TryRecoverAsync(inspection, path, matches, sources, current, baseline) is not null;
            Assert.Equal(condition == "shared", accepted); Assert.Equal(accepted ? File.ReadAllBytes(target) : image, File.ReadAllBytes(path));
            if (accepted) Assert.Contains(messages, text => text.Contains("Source-backed casefolded path tables and reserved directory terminators"));
            Assert.Empty(Directory.GetFiles(root, "*.joint-joliet-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    internal static void Descriptor(byte[] data, byte type, uint root, uint size, uint le, uint be, uint tableSize)
    {
        data[0] = type; "CD001"u8.CopyTo(data.AsSpan(1)); data[6] = 1; Both(data.AsSpan(80), 128); Both(data.AsSpan(132), tableSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(140), le); BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(148), be);
        Record(data.AsSpan(156), root, size, 2, [0]);
        (type == 1 ? Encoding.ASCII : Encoding.BigEndianUnicode).GetBytes("AL-MPS-A").CopyTo(data, 8);
        (type == 1 ? Encoding.ASCII : Encoding.BigEndianUnicode).GetBytes("v1.0 / 030598").CopyTo(data, 574);
        if (type == 2) "%/E"u8.CopyTo(data.AsSpan(88));
    }
    internal static int Table(Span<byte> p, uint extent, ushort parent, byte[] name, bool be)
    {
        int length = 8 + name.Length + (name.Length & 1); p = p[..length]; p.Clear(); p[0] = (byte)name.Length;
        if (be) { BinaryPrimitives.WriteUInt32BigEndian(p[2..], extent); BinaryPrimitives.WriteUInt16BigEndian(p[6..], parent); }
        else { BinaryPrimitives.WriteUInt32LittleEndian(p[2..], extent); BinaryPrimitives.WriteUInt16LittleEndian(p[6..], parent); }
        name.CopyTo(p[8..]); return length;
    }
    internal static int Record(Span<byte> p, uint extent, uint size, byte flags, byte[] name)
    {
        int length = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); p = p[..length]; p.Clear(); p[0] = (byte)length;
        Both(p[2..], extent); Both(p[10..], size); p[18] = 110; p[19] = p[20] = p[28] = p[31] = 1; p[25] = flags;
        p[32] = (byte)name.Length; name.CopyTo(p[33..]); return length;
    }
    static void Both(Span<byte> p, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(p, value); BinaryPrimitives.WriteUInt32BigEndian(p[4..], value); }
    sealed class ImmediateProgress(List<string> messages) : IProgress<string> { public void Report(string value) => messages.Add(value); }
}
