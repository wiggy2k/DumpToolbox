using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core;
using DumpToolbox.Core.Mastering;
using Xunit;
namespace DumpToolbox.Core.Tests;
public sealed class DicKnownEmptyAaRecoveryTests
{
    [Theory] [InlineData(1)] [InlineData(2)]
    public async Task UniformNativeVersionOneKeepsOriginalFileRecordBytes(int mode)
    {
        using var f = await Fixture.Create(mode, nativeVersioned: true);
        Assert.NotNull(await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline));
        Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
    }
    [Theory] [InlineData(1, "native-mixed")] [InlineData(2, "native-mixed")]
    [InlineData(1, "native-other-version")] [InlineData(2, "native-other-version")]
    [InlineData(1, "native-pvd-conflict")] [InlineData(2, "native-pvd-unknown")]
    public async Task ExpandedNativeEligibilityStillRequiresUniformVersionsAndCapturedIdenticalDescriptors(int mode, string fault)
    {
        using var f = await Fixture.Create(mode, fault, nativeVersioned: true, repeatedPrimary: true);
        if (fault == "native-pvd-unknown") f.RemoveNativeEvidence(17);
        var before = File.ReadAllBytes(f.Image);
        Assert.Null(await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline));
        Assert.Equal(before, File.ReadAllBytes(f.Image));
    }
    [Theory][InlineData(1)][InlineData(2)]
    public async Task AutomaticSharedPipelineUsesTheSameRoleAbsenceGuard(int mode)
    {
        using var f = await Fixture.Create(mode); var messages = new List<string>();
        Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(f.Inspection, f.Built, f.Matches, f.Sources,
            f.Current, false, f.Baseline, new Immediate(messages)) == true, string.Join(" | ", messages));
        Assert.Equal(File.ReadAllBytes(f.Target), File.ReadAllBytes(f.Image));
        Assert.Contains(messages, m => m.Contains("KNOWN EMPTY AA: actual size/CRC32/MD5/SHA1 matched"));
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task SourceBodyIsRevalidatedEvenWithoutNativePerFileHashes(bool mutate)
    {
        using var f = await Fixture.Create(1); f.Inspection = f.Inspection with { Entries = f.Inspection.Entries.Select(e => e with { Sha1 = null }).ToArray() };
        var progress = new Callback(s => { if (mutate && s.Contains("one source/native-derived")) { var m = f.Matches.Values.First(); File.WriteAllBytes(m.SourcePath, Enumerable.Repeat((byte)111, 12).ToArray()); File.SetLastWriteTimeUtc(m.SourcePath, f.Time.UtcDateTime); } });
        var result = await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(f.Inspection, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress);
        Assert.Equal(!mutate, result is not null);
    }
    [Theory][InlineData(1)][InlineData(2)]
    public async Task CompleteNativeAbsenceReplacesOnlyInheritedAppleDotTails(int mode)
    {
        using var f=await Fixture.Create(mode);var before=File.ReadAllBytes(f.Image);var messages=new List<string>();
        var result=await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(f.Inspection,f.Image,f.Matches,f.Sources,f.Current,f.Baseline,new Immediate(messages));
        Assert.True(result is not null,string.Join(" | ",messages));Assert.NotEqual(before,File.ReadAllBytes(f.Image));Assert.Equal(File.ReadAllBytes(f.Target),File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root,"*.known-empty-candidate"));
    }
    [Theory][InlineData("md5")][InlineData("sha1")][InlineData("native-missing")][InlineData("capture")][InlineData("known")][InlineData("source")][InlineData("zero")][InlineData("header")]
    public async Task RejectedCandidateRetainsBaseline(string fault)
    {
        using var f=await Fixture.Create(1);var i=f.Inspection;
        if(fault=="md5")i=i with{ExpectedImageMd5=new string('0',32)};
        if(fault=="sha1")i=i with{ExpectedImageSha1=new string('0',40)};
        if(fault=="native-missing")i=i with{CompanionPaths=[]};
        if(fault=="capture")i=i with{DicExactMainInfoLbas=new HashSet<long>{31}};
        if(fault=="known")f.PartialAt(31);
        if(fault=="source")f.Matches.Remove(f.Matches.Keys.First());
        if(fault=="zero")i=i with{DicExactZeroSectorLbas=new HashSet<long>{31}};
        if(fault=="header")f.MutateRaw(31,b=>b[14]^=1);
        var before=File.ReadAllBytes(f.Image);var hashes=await new HashCalculationService().CalculateAsync(f.Image,new());
        Assert.Null(await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(i,f.Image,f.Matches,f.Sources,f.Current,hashes));
        Assert.Equal(before,File.ReadAllBytes(f.Image));Assert.Empty(Directory.GetFiles(f.Root,"*.known-empty-candidate"));
    }
    [Fact]public void UnknownPartialAndKnownNonemptyAreDistinctFromKnownEmpty()
    {
        var r=new byte[34];r[0]=34;r[25]=2;r[32]=1;r[33]=0;var data=new byte[2048];r.CopyTo(data,0);var mask=Enumerable.Repeat(true,2048).ToArray();
        Assert.True(DicKnownEmptyAaRecoveryService.IsKnownEmptyDot(r,0,data,mask,0));mask[20]=false;Assert.False(DicKnownEmptyAaRecoveryService.IsKnownEmptyDot(r,0,data,mask,0));mask[20]=true;
        var withAa=r.Concat(new byte[]{65,65,14,2,0,0,0,0,0,0,0,0,0,0}).ToArray();withAa[0]=48;withAa.CopyTo(data,0);Assert.False(DicKnownEmptyAaRecoveryService.IsKnownEmptyDot(withAa,0,data,mask,0));
        Assert.False(DicKnownEmptyAaRecoveryService.IsKnownEmptyDot(r,1,data,mask,0));
    }
    [Theory][InlineData(1)][InlineData(2)]
    public async Task CapturedNonemptyDotTailAndParentVisibleAaRemainIntact(int mode)
    {
        using var f=await Fixture.Create(mode,"known-nonempty");
        var result=await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(f.Inspection,f.Image,f.Matches,f.Sources,f.Current,f.Baseline);
        Assert.NotNull(result);Assert.Equal(File.ReadAllBytes(f.Target),File.ReadAllBytes(f.Image));
        var frame=f.Frame(31);int user=mode==1?16:24;Assert.Equal(48,frame[user]);Assert.Equal(48,frame[user+48]);
        Assert.Equal(new byte[]{65,65,14,2},frame.AsSpan(user+34,4).ToArray());
    }
    [Theory][InlineData(1)][InlineData(2)]
    public async Task FileSemanticAppleTailsArePreserved(int mode)
    {
        using var f=await Fixture.Create(mode,"file-aa");var messages=new List<string>();
        var result=await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(f.Inspection,f.Image,f.Matches,f.Sources,f.Current,f.Baseline,new Immediate(messages));
        Assert.True(result is not null,string.Join(" | ",messages));Assert.Equal(File.ReadAllBytes(f.Target),File.ReadAllBytes(f.Image));
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task SourceMutationOrCancellationCannotPromote(bool cancel)
    {
        using var f=await Fixture.Create(2);var before=File.ReadAllBytes(f.Image);using var stop=new CancellationTokenSource();bool reached=false;
        var progress=new Callback(s=>{if(!s.Contains("one source/native-derived"))return;reached=true;if(cancel)stop.Cancel();else{var file=f.Matches.Values.First();File.WriteAllBytes(file.SourcePath,Enumerable.Repeat((byte)111,12).ToArray());File.SetLastWriteTimeUtc(file.SourcePath,f.Time.UtcDateTime);}});
        if(cancel)await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>new DicKnownEmptyAaRecoveryService().TryRecoverAsync(f.Inspection,f.Image,f.Matches,f.Sources,f.Current,f.Baseline,progress,stop.Token));
        else Assert.Null(await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(f.Inspection,f.Image,f.Matches,f.Sources,f.Current,f.Baseline,progress));
        Assert.True(reached);Assert.Equal(before,File.ReadAllBytes(f.Image));Assert.Empty(Directory.GetFiles(f.Root,"*.known-empty-candidate"));
    }
    internal sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "known-empty-fixture-" + Guid.NewGuid().ToString("N"));
        public string Sources => Path.Combine(Root, "files"); public string Image => Path.Combine(Root, "baseline.bin"); public string Target => Path.Combine(Root, "target.bin");
        public DateTimeOffset Time { get; } = new(1998, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public SkeletonInspectionResult Inspection = null!; public Dictionary<string, SkeletonSourceMatch> Matches = null!;
        public DicJolietNameUpdateResult Current = null!; public HashCalculationResult Baseline = null!; public SkeletonResurrectionResult Built = null!;
        private int mode; private string main = "";
        private static readonly (string Native, string Source, ushort Parent)[] Dirs = [("", "", 1), ("FOLDERA", "FolderA", 1), ("FOLDERZ", "FolderZ", 1), ("FOLDERA/NEST", "FolderA/Nest", 2)];

        public static async Task<Fixture> Create(int mode, string fault = "none", bool nativeVersioned = false, bool repeatedPrimary = false)
        {
            bool bridge = fault == "native-order-bridge";
            bool stem = fault.StartsWith("stem", StringComparison.Ordinal); bool typeM = fault.StartsWith("type-m", StringComparison.Ordinal); bool nativeOrder = fault.StartsWith("native-order", StringComparison.Ordinal);
            var dirs = nativeOrder && fault != "native-order-no-table-inversion" ? new (string Native, string Source, ushort Parent)[] { ("", "", 1), ("FOLDERZ", "FolderZ", 1), ("FOLDERA", "FolderA", 1), ("FOLDERA/NEST", "FolderA/Nest", 3) } : Dirs;
            var f = new Fixture { mode = mode }; Directory.CreateDirectory(f.Sources); foreach (var d in dirs.Skip(1)) Directory.CreateDirectory(Path.Combine(f.Sources, d.Source.Replace('/', Path.DirectorySeparatorChar)));
            var native = Enumerable.Range(0, 100).Select(_ => new byte[2048]).ToArray(); var entries = new List<SkeletonContentEntry>();
            var facts = new[] { (Native: stem ? "A.Z" : "ZEBRA.BIN", Source: stem ? "A.Z" : "Zebra.bin", Extent: fault == "stem-reversed" ? 81u : 80u), (Native: stem ? fault == "stem-tie" ? "A.A" : "A-.A" : "ALPHA.BIN", Source: stem ? fault == "stem-tie" ? "A.A" : "A-.A" : "Alpha.bin", Extent: fault == "stem-reversed" ? 80u : 81u), (Native: "FOLDERA/NEST/INSIDE.DAT", Source: "FolderA/Nest/Inside.dat", Extent: 82u) };
            if (fault == "stem-stable") facts = [("A.Z", "A.Z", 80u), ("A.A", "A.A", 81u), ("A-.A", "A-.A", 83u), ("FOLDERA/NEST/INSIDE.DAT", "FolderA/Nest/Inside.dat", 84u)];
            if (typeM) facts = [("ZEBRA.BIN", "Zebra.bin", 80u), ("ALPHA.BIN", "alpha.bin", 81u), ("FOLDERA/NEST/INSIDE.DAT", "FolderA/Nest/Inside.dat", 82u)];
            if (nativeOrder && fault != "native-order-no-record-inversion") facts = [("A.Z", "A.Z", 80u), ("A.A", "A.A", 81u), ("FOLDERA/NEST/INSIDE.DAT", "FolderA/Nest/Inside.dat", 82u)];
            foreach (var file in facts)
            {
                var data = Enumerable.Repeat((byte)file.Extent, 12).ToArray(); string path = Path.Combine(f.Sources, file.Source.Replace('/', Path.DirectorySeparatorChar)); File.WriteAllBytes(path, data); File.SetLastWriteTimeUtc(path, f.Time.UtcDateTime);
                entries.Add(new("/" + file.Native, file.Extent, data.Length, Convert.ToHexString(SHA1.HashData(data)), null, RequiresSource: true, RecordingTime: f.Time, IsoOriginalPath: "/" + file.Native));
            }
            uint nativeSize = Table(native[24], dirs.Select((d, n) => (d.Native, (uint)(20 + n), d.Parent)).ToArray(), false, false); Table(native[25], dirs.Select((d, n) => (d.Native, (uint)(20 + n), d.Parent)).ToArray(), true, false);
            if (typeM) native[25][9] = 154;
            uint tl = fault == "layout-gap" ? 36u : 34u, tm = tl + 1;
            var target = native.Select(b => b.ToArray()).ToArray(); var next = new Dictionary<string, uint>(StringComparer.Ordinal) { [""] = 30, ["FolderA"] = 31, ["FolderA/Nest"] = 33, ["FolderZ"] = 32 };
            if (nativeOrder && fault != "native-order-no-table-inversion") { next["FolderZ"] = 31; next["FolderA"] = 32; }
            if (fault is "stem-toast" or "stem-locked") { next["FolderA/Nest"] = 32; next["FolderZ"] = 33; }
            uint svdSize = Table(target[tl], dirs.Select(d => (d.Source, next[d.Source], d.Parent)).ToArray(), false, true); Table(target[tm], dirs.Select(d => (d.Source, next[d.Source], d.Parent)).ToArray(), true, true);
            if (typeM) target[tm][9] = 154;
            foreach (int lba in new[] { 16, 17 })
            {
                var p = native[lba]; p[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1; Both(p.AsSpan(80), 100); Both(p.AsSpan(132), lba == 16 ? nativeSize : svdSize); p[120] = p[123] = p[124] = p[127] = 1; p[129] = p[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(140), lba == 16 ? 24u : tl); BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(144), lba == 16 ? 24u : tl);
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(148), lba == 16 ? 25u : tm); BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(152), lba == 16 ? 25u : tm); Record(p.AsSpan(156), lba == 16 ? 20u : 30u, 2048, true, [0]);
                if (fault == "profile") "NERO BURNING ROM"u8.CopyTo(p.AsSpan(574));
                if (fault == "stem-toast")
                { "APPLE COMPUTER, INC., TYPE: 0002"u8.CopyTo(p.AsSpan(8)); "TOAST ISO 9660 BUILDER"u8.CopyTo(p.AsSpan(574)); }
                if (fault == "stem-locked") "NERO BURNING ROM"u8.CopyTo(p.AsSpan(574));
            }
            "%/@"u8.CopyTo(native[17].AsSpan(88)); native[18][0] = 255; "CD001"u8.CopyTo(native[18].AsSpan(1)); native[18][6] = 1;
            if (repeatedPrimary) { native[19] = native[18].ToArray(); native[18] = native[17].ToArray(); native[17] = native[16].ToArray(); }
            if (fault == "native-pvd-conflict") native[17][40] ^= 1;
            for (int n = 0; n < dirs.Length; n++)
            {
                var dir = dirs[n]; int at = 0; uint extent = (uint)(20 + n); Add(native, extent, ref at, extent, true, [0],fault=="known-nonempty"&&n==1); Add(native, extent, ref at, (uint)(20 + dir.Parent - 1), true, [1],fault=="known-nonempty"&&n==1);
                var rows = dirs.Select((d, index) => (d, index)).Where(v => v.index > 0 && v.d.Parent == n + 1).Select(v => (Name: Leaf(v.d.Native), Extent: (uint)(20 + v.index), Directory: true))
                    .Concat(facts.Where(v => Parent(v.Native) == dir.Native).Select(v => (Name: Leaf(v.Native) + (fault == "native-other-version" ? ";2" : fault == "native-mixed" && v.Extent == 80 ? "" : nativeVersioned || fault == "native-versioned" ? ";1" : ""), v.Extent, Directory: false))).ToArray();
                if (fault == "no-inversion") rows = rows.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var row in rows.OrderBy(v => (nativeOrder || fault is "stem-tie" or "stem-stable") && n == 0 ? v.Name.StartsWith("A.Z", StringComparison.Ordinal) ? 0 : v.Name.StartsWith("A.A", StringComparison.Ordinal) ? 1 : 2 : 0).ThenBy(v=>v.Name,StringComparer.Ordinal)) Add(native, extent, ref at, row.Extent, row.Directory, Encoding.ASCII.GetBytes(row.Name), !stem && !typeM && !nativeOrder && row.Directory||fault=="file-aa");
                // Independently assemble the target in captured PRIMARY record
                // sequence, not by invoking the production metadata serializer.
                at = 0; extent = next[dir.Source]; Add(target, extent, ref at, extent, true, [0],fault=="known-nonempty"&&n==1); Add(target, extent, ref at, next[dirs[dir.Parent - 1].Source], true, [1],fault=="known-nonempty"&&n==1);
                string Display((string Name, uint Extent, bool Directory) row) => row.Directory ? Leaf(dirs.Single(v => v.Native == (dir.Native == "" ? row.Name : dir.Native + "/" + row.Name)).Source) : Leaf(facts.Single(v => v.Extent == row.Extent).Source);
                var targetRows = typeM ? rows.OrderBy(Display, StringComparer.Ordinal) : rows.OrderBy(v => nativeOrder && n == 0 ? v.Name.StartsWith("A.Z", StringComparison.Ordinal) ? 0 : v.Name.StartsWith("A.A", StringComparison.Ordinal) ? 1 : 2 : fault == "stem-stable" && n == 0 ? v.Name.StartsWith("A.A", StringComparison.Ordinal) ? 0 : v.Name.StartsWith("A.Z", StringComparison.Ordinal) ? 1 : v.Name.StartsWith("A-.A", StringComparison.Ordinal) ? 2 : 3 : stem && n == 0 ? v.Name == "A.Z" ? 0 : v.Name is "A-.A" or "A.A" ? 1 : 2 : 0).ThenBy(v=>v.Name,StringComparer.Ordinal);
                foreach (var row in targetRows)
                {
                    string name = row.Directory ? Leaf(dirs.Single(v => v.Native == (dir.Native == "" ? row.Name : dir.Native + "/" + row.Name)).Source) : Leaf(facts.Single(v => v.Extent == row.Extent).Source);
                    Add(target, extent, ref at, row.Directory ? next[dirs.Single(v => v.Native == (dir.Native == "" ? row.Name : dir.Native + "/" + row.Name)).Source] : row.Extent, row.Directory, Encoding.BigEndianUnicode.GetBytes(name + (row.Directory || fault is "stem-unversioned" or "stem-toast" or "stem-locked" ? "" : ";1")), !stem && !typeM && !nativeOrder && row.Directory||fault=="file-aa");
                }
            }
            for (int n = 16; n <= 25; n++) target[n] = native[n].ToArray(); if (typeM) facts = [("ZEBRA.BIN", "Zebra.bin", 80u), ("ALPHA.BIN", "alpha.bin", 81u), ("FOLDERA/NEST/INSIDE.DAT", "FolderA/Nest/Inside.dat", 82u)];
            if (nativeOrder && fault != "native-order-no-record-inversion") facts = [("A.Z", "A.Z", 80u), ("A.A", "A.A", 81u), ("FOLDERA/NEST/INSIDE.DAT", "FolderA/Nest/Inside.dat", 82u)];
            foreach (var file in facts) File.ReadAllBytes(Path.Combine(f.Sources, file.Source.Replace('/', Path.DirectorySeparatorChar))).CopyTo(target[file.Extent], 0);
            string original = Path.Combine(f.Root, "native.bin"), log = Path.Combine(f.Root, "disc_volDesc.txt"); f.main = Path.Combine(f.Root, "disc_mainInfo.txt");
            if (bridge)
            {
                foreach (int lba in Enumerable.Range(16, repeatedPrimary ? 3 : 2))
                { "CD-RTOS CD-BRIDGE"u8.CopyTo(native[lba].AsSpan(8)); native[lba].AsSpan(8,32)[17..].Fill(32); target[lba] = native[lba].ToArray(); }
                void Xa(byte[] page, byte number)
                {
                    var output = new byte[2048]; int dest = 0;
                    for (int at = 0; at < 2048 && page[at] != 0; at += page[at])
                    {
                        int length = page[at]; page.AsSpan(at,length).CopyTo(output.AsSpan(dest));
                        output[dest] = checked((byte)(length+14));
                        new byte[] {0,0,0,0,0,0,88,65,number,0,0,0,0,0}.CopyTo(output,dest+length); dest += length+14;
                    }
                    output.CopyTo(page,0);
                }
                foreach (int lba in Enumerable.Range(20,4)) Xa(native[lba],22);
                foreach (int lba in Enumerable.Range(30,4)) Xa(target[lba],200);
                foreach (int lba in Enumerable.Range(20,4)) target[lba]=native[lba].ToArray();
            }
            var originalBytes = Raw(native, mode); var targetBytes = Raw(target, mode); originalBytes[90 * 2352 + 14] ^= 1; targetBytes[90 * 2352 + 14] ^= 1;
            File.WriteAllBytes(original, originalBytes); File.WriteAllBytes(f.Target, targetBytes);
            var text = new StringBuilder($"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 100\nPath Table Size: {nativeSize}\nLocation of Occurrence of Path Table: 24\n========== LBA[000024, 0x00018]: Path Table Record ==========\n");
            foreach (var item in dirs.Select((d, n) => (d, n))) { string name = item.n == 0 ? "\0" : Leaf(item.d.Native); text.Append($"Length of Directory Identifier: {name.Length}\nPosition of Extent: {20 + item.n}\nNumber of Upper Directory: {item.d.Parent}\nDirectory Identifier: {name}\n\n"); }
            File.WriteAllText(log, text.ToString()); var dump = new StringBuilder("========== Check Volume Descriptor ==========\n"); for (int n = 16; n <= 25; n++) Dump(dump, n, native[n]); File.WriteAllText(f.main, dump.ToString());
            var inspection = new SkeletonInspectionResult(original, log, SkeletonImageKind.Raw2352, 2352, 0, 100, entries, "TEST", entries.Count, 0, SkeletonSourceKind.DiscImageCreator,
                CompanionPaths: [f.main], DicExactRawSectorOverrides: new Dictionary<long, byte[]> { [90] = originalBytes.AsSpan(90 * 2352, 2352).ToArray() });
            var resurrection = new SkeletonResurrectionService(); f.Matches = (await resurrection.MatchSourcesAsync(inspection, f.Sources, true, true, false)).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase); Assert.Equal(facts.Length, f.Matches.Count);
            var importer = new DicLogImportService(); var initial = await importer.PreviewMatchedJolietNamesAsync(inspection, f.Matches, f.Sources, false); Assert.True(initial.Update.Updated); f.Current = initial.Update;
            if (bridge)
            { initial = await importer.PreviewMatchedJolietVariationAsync(inspection, f.Matches, f.Sources, false, new(JolietRecordOrdering.CaseSensitiveUcs2Identifier,JolietPathTableOrdering.CaseSensitiveUcs2Identifier,true,JolietNameShortening.Preserve,false)); Assert.True(initial.Update.Updated); f.Current=initial.Update; }
            else if (typeM || nativeOrder)
            { initial = await importer.PreviewMatchedJolietVariationAsync(inspection, f.Matches, f.Sources, false, new(typeM && fault != "type-m-casefold" ? JolietRecordOrdering.PreservePrimaryRecordOrder : JolietRecordOrdering.CaseInsensitiveUcs2Identifier, nativeOrder ? JolietPathTableOrdering.CaseInsensitiveUcs2Identifier : f.Current.PathTableOrdering!.Value, true, JolietNameShortening.Preserve, false)); Assert.True(initial.Update.Updated); f.Current = initial.Update; }
            if (fault == "stem-unversioned")
            { initial = await importer.PreviewMatchedJolietVariationAsync(inspection, f.Matches, f.Sources, false, new(f.Current.RecordOrdering!.Value, f.Current.PathTableOrdering!.Value, false, JolietNameShortening.Preserve, false)); Assert.True(initial.Update.Updated); f.Current = initial.Update; }
            string named = Path.Combine(f.Root, "named.bin"); await importer.MaterializeJolietPreviewAsync(original, named, initial); inspection = inspection with { MaterializedSkeletonPath = named };
            f.Built = await resurrection.ResurrectAsync(inspection, f.Matches, f.Image, false, deferEofRecovery: true); Assert.Equal(0, f.Built.MissingEntries);
            var wanted = await new HashCalculationService().CalculateAsync(f.Target, new()); f.Baseline = await new HashCalculationService().CalculateAsync(f.Image, new());
            f.Inspection = inspection with { SkeletonPath = f.Image, MaterializedSkeletonPath = null, ExpectedImageCrc32 = wanted.Hashes["CRC32"], ExpectedImageMd5 = wanted.Hashes["MD5"], ExpectedImageSha1 = wanted.Hashes["SHA-1"] };
            return f;
        }
        public async Task AssertIndependentControlsFail()
        {
            var importer = new DicLogImportService(); var screen = new ImageCrc32Patches(Baseline.FileLength, Convert.ToUInt32(Baseline.Hashes["CRC32"], 16)); uint wanted = Convert.ToUInt32(Inspection.ExpectedImageCrc32, 16);
            foreach (var policy in new[] {
                new JolietNamingVariation(JolietRecordOrdering.PreservePrimaryRecordOrder,Current.PathTableOrdering!.Value,false,JolietNameShortening.Preserve,false,DirectoryAllocation:JolietDirectoryAllocation.ContiguousPathTable,AllocateDirectoriesInRecordOrder:true),
                new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveUcs2Identifier,Current.PathTableOrdering!.Value,false,JolietNameShortening.Preserve,false,DirectoryAllocation:JolietDirectoryAllocation.ContiguousDepthFirst,AllocateDirectoriesInRecordOrder:true),
                new JolietNamingVariation(JolietRecordOrdering.PreservePrimaryRecordOrder,Current.PathTableOrdering!.Value,true,JolietNameShortening.Preserve,false,DirectoryAllocation:JolietDirectoryAllocation.ContiguousDepthFirst,AllocateDirectoriesInRecordOrder:true) })
            { var p = await importer.PreviewMatchedJolietVariationAsync(Inspection, Matches, Sources, false, policy); Assert.True(p.Update.Updated); Assert.NotEqual(wanted, screen.Calculate(p.Patches)); }
        }
        public byte[] Frame(int lba) => File.ReadAllBytes(Image).AsSpan(lba * 2352, 2352).ToArray();
        public void RemoveNativeEvidence(int lba)
        { var text = new StringBuilder("========== Check Volume Descriptor ==========\n"); for (int n = 16; n <= 25; n++) if (n != lba) Dump(text, n, Frame(n).AsSpan(mode == 1 ? 16 : 24, 2048).ToArray()); File.WriteAllText(main, text.ToString()); }
        public void MutateRaw(int lba, Action<byte[]> mutate) { var all = File.ReadAllBytes(Image); var frame = all.AsSpan(lba * 2352, 2352).ToArray(); mutate(frame); frame.CopyTo(all, lba * 2352); File.WriteAllBytes(Image, all); }
        public void Mutate(int lba, Action<byte[]> mutate) => MutateRaw(lba, frame => { int u = mode == 1 ? 16 : 24; var payload = frame.AsSpan(u, 2048).ToArray(); mutate(payload); payload.CopyTo(frame, u); SkeletonResurrectionService.RebuildForm1ProtectionFields(frame); });
        public void PartialAt(int lba)
        { var frame=Frame(lba);CdPregapScrambleService.ScrambleSectorInPlace(frame);var shifted=new byte[2352];frame.AsSpan(0,1328).CopyTo(shifted.AsSpan(1024));var text=new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n");Dump(text,lba,shifted);File.AppendAllText(main,text.ToString()); }
        public void PartialCapture()
        {
            var frame = Frame(30); CdPregapScrambleService.ScrambleSectorInPlace(frame); var shifted = new byte[2352]; frame.AsSpan(0, 1328).CopyTo(shifted.AsSpan(1024));
            var text = new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n"); Dump(text, 30, shifted); File.AppendAllText(main, text.ToString());
            var known = DicLogImportService.ReadFillEvidence(Inspection, default)[30]; Assert.True(known.Known[70]); Assert.False(known.Known[1900]);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private static uint Table(byte[] target, (string Path, uint Extent, ushort Parent)[] rows, bool big, bool unicode)
    { int at = 0; foreach (var row in rows) { var id = row.Path == "" ? new byte[] { 0 } : (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetBytes(Leaf(row.Path)); target[at] = (byte)id.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(target.AsSpan(at + 2), row.Extent); BinaryPrimitives.WriteUInt16BigEndian(target.AsSpan(at + 6), row.Parent); } else { BinaryPrimitives.WriteUInt32LittleEndian(target.AsSpan(at + 2), row.Extent); BinaryPrimitives.WriteUInt16LittleEndian(target.AsSpan(at + 6), row.Parent); } id.CopyTo(target, at + 8); at += 8 + id.Length + (id.Length & 1); } return (uint)at; }
    private static void Add(byte[][] target, uint extent, ref int at, uint address, bool directory, byte[] name, bool aa = false) { int start=at; at += Record(target[extent].AsSpan(at), address, directory ? 2048u : 12u, directory, name); if(aa){ new byte[]{65,65,14,2,0,0,0,0,0,0,0,0,0,0}.CopyTo(target[extent],at); target[extent][start]+=14;at+=14;} }
    private static int Record(Span<byte> target, uint extent, uint length, bool directory, byte[] name) { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var r = target[..n]; r.Clear(); r[0] = (byte)n; Both(r[2..], extent); Both(r[10..], length); r[18] = 98; r[19] = r[20] = r[28] = r[31] = 1; r[25] = directory ? (byte)2 : (byte)0; r[32] = (byte)name.Length; name.CopyTo(r[33..]); return n; }
    private static byte[] Raw(byte[][] pages, int mode) { var all = new byte[pages.Length * 2352]; for (int lba = 0; lba < pages.Length; lba++) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, pages[lba], all.AsSpan(lba * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(lba, pages[lba], 0, 0, 8, 0, all.AsSpan(lba * 2352, 2352)); } return all; }
    private static void Dump(StringBuilder text, int lba, byte[] bytes) { text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel =========="); for (int n = 0; n < bytes.Length; n += 16) text.AppendLine($"{n:X4} : " + string.Join(' ', bytes.AsSpan(n, Math.Min(16, bytes.Length - n)).ToArray().Select(b => b.ToString("X2")))); }
    private static void Both(Span<byte> b, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(b, value); BinaryPrimitives.WriteUInt32BigEndian(b[4..], value); }
    private static string Parent(string p) { int at = p.LastIndexOf('/'); return at < 0 ? "" : p[..at]; }
    private static string Leaf(string p) => p[(p.LastIndexOf('/') + 1)..];
    private sealed class Immediate(List<string> values) : IProgress<string> { public void Report(string value) => values.Add(value); }
    private sealed class Callback(Action<string> callback) : IProgress<string> { public void Report(string value) => callback(value); }
}










