using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class NeroRootParentLengthTests
{
    [Theory]
    [InlineData(2048, true)][InlineData(67584, true)]
    [InlineData(0, false)][InlineData(2049, false)][InlineData(8388609, false)]
    public void ExplicitLoggedTemplateCandidateUsesOnlyBoundedAlignedEvidence(long length, bool selected)
        => Assert.Equal(selected ? length : (long?)null,
            DicLogImportService.SelectLoggedNeroRootParentLength("", length, useLoggedTemplate: true));

    [Theory]
    [InlineData("NERO___BURNING_ROM", 2048, true)]
    [InlineData("NERO - BURNING ROM", 2048, true)]
    [InlineData("OTHER", 2048, false)]
    [InlineData("NERO___BURNING_ROM", 67584, false)]
    [InlineData("NERO___BURNING_ROM", 0, false)]
    public void OnlyLoggedOneSectorNeroTemplateIsSelected(string app, long length, bool selected)
        => Assert.Equal(selected ? 2048L : (long?)null, DicLogImportService.SelectLoggedNeroRootParentLength(app, length));

    [Theory]
    [InlineData("NERO___BURNING_ROM", 2048, false, 2048, false)]
    [InlineData("NERO - BURNING ROM", 2048, false, 2048, false)]
    [InlineData("OTHER", 2048, false, 4096, false)]
    [InlineData("NERO___BURNING_ROM", 67584, false, 4096, false)]
    [InlineData("NERO___BURNING_ROM", 2048, true, 4096, false)]
    [InlineData("OTHER", 2048, false, 2048, true)]
    [InlineData("OTHER", 2048, true, 4096, true)]
    public async Task RootBodyCanExpandWithoutChangingLoggedNeroParentTemplate(string app, uint loggedLength, bool conflict, uint expected, bool useLogged)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            byte[] image = new byte[100 * 2048];
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Both(pvd.AsSpan(80), 100); Both(pvd.AsSpan(132), 10);
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 19);
            Encoding.ASCII.GetBytes(app).CopyTo(pvd, 574); Record(pvd.AsSpan(156), 20, 2048, 2, [0]);
            pvd.CopyTo(image, 16 * 2048);
            byte[] svd = (byte[])pvd.Clone(); svd[0] = 2; "%/E"u8.CopyTo(svd.AsSpan(88));
            BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(140), 23);
            BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(148), 24);
            Record(svd.AsSpan(156), 21, 4096, 2, [0]); svd.CopyTo(image, 17 * 2048);
            image[18 * 2048] = 255; "CD001"u8.CopyTo(image.AsSpan(18 * 2048 + 1)); image[18 * 2048 + 6] = 1;
            image[19 * 2048] = 1; BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(19 * 2048 + 2), 20);
            image[19 * 2048 + 6] = 1;
            int pos = 0; pos += Record(image.AsSpan(20 * 2048 + pos), 20, 2048, 2, [0]);
            int parent = pos; pos += Record(image.AsSpan(20 * 2048 + pos), 20, loggedLength, 2, [1]);
            if (conflict) BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(20 * 2048 + parent + 14), loggedLength + 1);
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            string sources = Path.Combine(root, "files"); Directory.CreateDirectory(sources);
            for (int n = 0; n < 35; n++)
            {
                string alias = $"F{n:D7}.DAT", name = $"Long filename number {n:D3}.dat";
                pos += Record(image.AsSpan(20 * 2048 + pos), (uint)(40 + n), 1, 0, Encoding.ASCII.GetBytes(alias + ";1"));
                var entry = new SkeletonContentEntry("/" + alias, (uint)(40 + n), 1, null, null, RequiresSource: true);
                entries.Add(entry); string file = Path.Combine(sources, name); File.WriteAllBytes(file, [(byte)n]);
                matches[entry.Path] = new(entry, file, "", false, SourceRelativePath: name);
            }
            Assert.True(pos < 2048);
            string path = Path.Combine(root, "metadata.iso"); File.WriteAllBytes(path, image);
            string log = Path.Combine(root, "disc_volDesc.txt"); File.WriteAllText(log, "");
            var inspection = new SkeletonInspectionResult(path, log, SkeletonImageKind.Cooked2048, 2048, 0, 100,
                entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator);
            var update = await new DicLogImportService().ApplyMatchedJolietNamesAsync(inspection, matches, sources, true,
                namingVariation: useLogged ? new(JolietRecordOrdering.CaseSensitiveUcs2Identifier, JolietPathTableOrdering.CaseSensitiveUcs2Identifier,
                    true, JolietNameShortening.Preserve, false, UseLoggedRootParentLength: true) : null);
            Assert.True(update.Updated, string.Join("\n", update.Warnings));
            byte[] actual = File.ReadAllBytes(path); int start = 21 * 2048, dotdot = actual[start];
            Assert.Equal(4096u, BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(start + 10)));
            Assert.Equal(expected, BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(start + dotdot + 10)));
            Assert.Equal(expected, BinaryPrimitives.ReadUInt32BigEndian(actual.AsSpan(start + dotdot + 14)));
            Assert.True(image.AsSpan(20 * 2048, 2048).SequenceEqual(actual.AsSpan(20 * 2048, 2048)));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Both(Span<byte> p, uint v)
    { BinaryPrimitives.WriteUInt32LittleEndian(p, v); BinaryPrimitives.WriteUInt32BigEndian(p[4..], v); }
    private static int Record(Span<byte> p, uint lba, uint length, byte flags, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); p[..size].Clear(); p[0] = (byte)size;
        Both(p[2..], lba); Both(p[10..], length); p[18] = 103; p[19] = 9; p[20] = 8; p[25] = flags;
        p[28] = 1; p[31] = 1; p[32] = (byte)name.Length; name.CopyTo(p[33..]); return size;
    }
}
