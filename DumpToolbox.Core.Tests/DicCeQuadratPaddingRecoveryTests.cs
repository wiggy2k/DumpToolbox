using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicCeQuadratPaddingRecoveryTests
{
    [Fact]
    public async Task StartupBufferSeedsStillRequireSolvedRemainingClassesAndWholeImageHashes()
    {
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        try
        {
            var image = Image(1); image.AsSpan(20 * 2352 + 16, 2048).Clear();
            Record(image.AsSpan(20 * 2352 + 16), 20, 2, [0]); Record(image.AsSpan(20 * 2352 + 16 + 34), 20, 2, [1]);
            int pos = 68; var pads = new List<int>();
            for (int n = 0; n < 5; n++)
            {
                var identifier = Encoding.BigEndianUnicode.GetBytes(new string('A', n + 3));
                pads.Add(20 * 2352 + 16 + pos + 33 + identifier.Length);
                pos += Record(image.AsSpan(20 * 2352 + 16 + pos), (uint)(40 + n), 0, identifier);
            }
            SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(20 * 2352, 2352));
            var target = (byte[])image.Clone(); byte[] values = [0xbf, 1, 37, 91, 222];
            for (int n = 0; n < pads.Count; n++) target[pads[n]] = values[n];
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(20 * 2352, 2352));
            string path = Path.Combine(folder, "actual.bin"), expected = Path.Combine(folder, "target.bin");
            File.WriteAllBytes(path, image); File.WriteAllBytes(expected, target);
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var i = Inspection(path) with { ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"] };
            Assert.NotNull(await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(i, path));
            Assert.Equal(target, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ClosingMarkerRequiresUnprotectedZeroSpaceAndCompleteZeroPayloadTail(bool logged, bool dirtyTail)
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] image = Image(1); Array.Resize(ref image, 256 * 2352);
            for (int n = 64; n < 256; n++) { image[n * 2352 + 15] = 1; SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(n * 2352, 2352)); }
            Both(image.AsSpan(16 * 2352 + 16 + 80), 80);
            if (dirtyTail) image[255 * 2352 + 16] = 1;
            File.WriteAllBytes(path, image);
            var i = Inspection(path) with { SectorCount = 256, DicExactMainInfoLbas = logged ? new HashSet<long> { 105 } : null };
            var patch = DicCeQuadratPaddingRecoveryService.PreviewPostVolumeMarker(i, path, default);
            Assert.Equal(!logged && !dirtyTail, patch is not null);
            if (patch is not null) { Assert.Equal(105 * 2352, patch.Offset); Assert.All(patch.Replacement.Skip(16).Take(2048), value => Assert.Equal(0x11, value)); }
            Assert.Equal(image, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task ReusedIdentifierBufferSpansDirectoriesUntilLongerNamesOverwriteIt(bool knownPadding, bool wrongHash, bool local)
    {
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        try
        {
            byte[] image = Image(1); int rootFile = 0, childFirst = 0, childLast = 0;
            Populate();
            void Populate()
            {
                var root = image.AsSpan(20 * 2352 + 16, 2048); root.Clear();
                Record(root, 20, 2, [0]); Record(root[34..], 20, 2, [1]);
                int pos = 68; pos += Record(root[pos..], 21, 2, Encoding.BigEndianUnicode.GetBytes("DD"));
                rootFile = pos; Record(root[pos..], 40, 0, Encoding.BigEndianUnicode.GetBytes("AAAA"));
                var child = image.AsSpan(21 * 2352 + 16, 2048); child.Clear();
                Record(child, 21, 2, [0]); Record(child[34..], 20, 2, [1]);
                pos = 68; childFirst = pos; pos += Record(child[pos..], 41, 0, Encoding.BigEndianUnicode.GetBytes("AAAA"));
                pos += Record(child[pos..], 42, 0, Encoding.BigEndianUnicode.GetBytes("LongLong"));
                childLast = pos; Record(child[pos..], 43, 0, Encoding.BigEndianUnicode.GetBytes("AAAA"));
                SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(20 * 2352, 2352));
                SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(21 * 2352, 2352));
            }
            var target = (byte[])image.Clone();
            target[20 * 2352 + 16 + 68 + 33 + 4] = local ? (byte)0 : (byte)145;
            target[20 * 2352 + 16 + rootFile + 33 + 8] = 83;
            target[21 * 2352 + 16 + childFirst + 33 + 8] = local ? (byte)174 : (byte)83;
            Assert.Equal(0, target[21 * 2352 + 16 + childLast + 33 + 8]);
            // A combined candidate spans both directory sectors, including a
            // non-padding name change. Preserve that change while solving pads.
            var named = image.AsSpan(20 * 2352, 2 * 2352).ToArray();
            named[16 + rootFile + 34] = (byte)'B'; target[20 * 2352 + 16 + rootFile + 34] = (byte)'B';
            SkeletonResurrectionService.RebuildForm1ProtectionFields(named.AsSpan(0, 2352));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(20 * 2352, 2352));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(21 * 2352, 2352));
            string path = Path.Combine(folder, "actual.bin"), expected = Path.Combine(folder, "target.bin");
            File.WriteAllBytes(path, image); File.WriteAllBytes(expected, target);
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            var inspection = Inspection(path) with { ExpectedImageCrc32 = hashes.Hashes["CRC32"],
                ExpectedImageMd5 = wrongHash ? new string('0', 32) : hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"],
                DicExactMainInfoLbas = knownPadding ? new HashSet<long> { 21 } : null };
            var patch = new ImageBytePatch(20 * 2352, image.AsSpan(20 * 2352, 2 * 2352).ToArray(), named);
            var result = await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(inspection, path, metadataPatches: [patch]);
            bool accepted = !knownPadding && !wrongHash;
            Assert.Equal(accepted, result is not null); Assert.Equal(accepted ? target : image, File.ReadAllBytes(path));
            if (accepted) Assert.Equal(path, result!.FilePath);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrimaryDirectoryAlignmentCanBeSolvedTogetherWithFooterButNeverOverrideLoggedRoot(bool logged)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var baseline=Image(1);baseline.AsSpan(20*2352,2352).CopyTo(baseline.AsSpan(21*2352,2352));
            Both(baseline.AsSpan(16*2352+16+158),21);Both(baseline.AsSpan(16*2352+16+166),2048);
            baseline[21*2352+16+68+25]=2;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(baseline.AsSpan(16*2352,2352));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(baseline.AsSpan(21*2352,2352));
            var target=(byte[])baseline.Clone();int slot=DicCeQuadratRootPaddingSearch.ReadSlots(target.AsSpan(21*2352+16,2048),new bool[2048])[0];
            target[21*2352+16+slot]=115;target[63*2352+16]=67;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(21*2352,2352));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(63*2352,2352));
            string path=Path.Combine(root,"baseline.bin"),expectedPath=Path.Combine(root,"expected.bin");File.WriteAllBytes(path,baseline);File.WriteAllBytes(expectedPath,target);
            var hashes=await new HashCalculationService().CalculateAsync(expectedPath,new());
            var inspection=Inspection(path) with {ExpectedImageCrc32=hashes.Hashes["CRC32"],ExpectedImageMd5=hashes.Hashes["MD5"],ExpectedImageSha1=hashes.Hashes["SHA-1"],DicExactMainInfoLbas=logged?new HashSet<long>{21}:null};
            var footer=new ImageBytePatch(63*2352,baseline.AsSpan(63*2352,2352).ToArray(),target.AsSpan(63*2352,2352).ToArray());
            var result=await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(inspection,path,metadataPatches:[footer]);
            Assert.Equal(!logged,result is not null);Assert.Equal(logged?baseline:target,File.ReadAllBytes(path));
        }
        finally {Directory.Delete(root,true);}
    }
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task PaddingCandidatesRequireEveryOriginalHash(int mode, bool wrongStrongHash)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root,"baseline.bin"), expectedPath = Path.Combine(root,"expected.bin");
            byte[] image = Image(mode); var target = (byte[])image.Clone(); int user = mode == 1 ? 16 : 24;
            int[] slots = DicCeQuadratRootPaddingSearch.ReadSlots(target.AsSpan(20*2352+user,2048), new bool[2048]);
            Assert.Equal(4, slots.Length);
            for(int n=0;n<slots.Length;n++) target[20*2352+user+slots[n]] = n==0?(byte)173:(byte)1;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(target.AsSpan(20*2352,2352));
            File.WriteAllBytes(path,image);File.WriteAllBytes(expectedPath,target);
            var hashes = await new HashCalculationService().CalculateAsync(expectedPath,new());
            var inspection = Inspection(path) with { ExpectedImageCrc32=hashes.Hashes["CRC32"],
                ExpectedImageMd5=wrongStrongHash?new string('0',32):hashes.Hashes["MD5"], ExpectedImageSha1=hashes.Hashes["SHA-1"] };
            var result = await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(inspection,path);
            Assert.Equal(!wrongStrongHash,result is not null);
            Assert.Equal(wrongStrongHash?image:target,File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(root,"*.cequadrat-padding-candidate"));
        }
        finally {Directory.Delete(root,true);}
    }

    [Fact]
    public void PaddingDeltasRemainCorrectAfterOtherNamedMetadataChanges()
    {
        string path=Path.GetTempFileName();
        try
        {
            byte[] image=Image(2); File.WriteAllBytes(path,image);uint current=Crc32.Compute(image);
            var screen=new ImageCrc32Patches(image.Length,current);
            var search=DicCeQuadratRootPaddingSearch.Create(Inspection(path),path,screen,current,default)!;
            var original=image.AsSpan(20*2352,2352).ToArray();var named=(byte[])original.Clone();named[24+68+34]=(byte)'Z';
            SkeletonResurrectionService.RebuildForm1ProtectionFields(named);
            var target=(byte[])named.Clone();int[] slots=DicCeQuadratRootPaddingSearch.ReadSlots(named.AsSpan(24,2048),new bool[2048]);
            target[24+slots[1]]=41;target[24+slots[3]]=1;SkeletonResurrectionService.RebuildForm1ProtectionFields(target);
            var targetImage=(byte[])image.Clone();target.CopyTo(targetImage,20*2352);uint expected=Crc32.Compute(targetImage);
            IReadOnlyList<ImageBytePatch> naming=[new(20*2352,original,named)];
            Assert.Contains(search.Find(naming,screen.Calculate(naming)^expected,default), patches =>
                screen.Calculate(patches)==expected && patches.Single().Replacement.AsSpan().SequenceEqual(target));
        }
        finally {File.Delete(path);}
    }

    [Fact]
    public void LoggedRootBytesCannotBeChangedByPaddingSearch()
    {
        string path=Path.GetTempFileName();
        try
        {
            byte[] image=Image(2);File.WriteAllBytes(path,image);uint crc=Crc32.Compute(image);
            Assert.Null(DicCeQuadratRootPaddingSearch.Create(Inspection(path) with {DicExactMainInfoLbas=new HashSet<long>{20}},
                path,new(image.Length,crc),crc,default));
            int[] slots=DicCeQuadratRootPaddingSearch.ReadSlots(image.AsSpan(20*2352+24,2048),new bool[2048]);
            var known=new bool[2048];known[slots[0]]=true;
            Assert.DoesNotContain(slots[0],DicCeQuadratRootPaddingSearch.ReadSlots(image.AsSpan(20*2352+24,2048),known));
        }
        finally {File.Delete(path);}
    }

    private static SkeletonInspectionResult Inspection(string path)=>new(path,"",SkeletonImageKind.Raw2352,2352,0,64,[],"",0,0,SkeletonSourceKind.DiscImageCreator);
    private static byte[] Image(int mode)
    {
        var image=new byte[64*2352];int user=mode==1?16:24;
        for(int n=0;n<64;n++)image[n*2352+15]=(byte)mode;
        var pvd=image.AsSpan(16*2352+user,2048);pvd[0]=1;"CD001"u8.CopyTo(pvd[1..]);pvd[6]=1;"CeQuadrat ISO formatter"u8.CopyTo(pvd[446..]);
        var svd=image.AsSpan(17*2352+user,2048);svd[0]=2;"CD001"u8.CopyTo(svd[1..]);svd[6]=1;"%/@"u8.CopyTo(svd[88..]);Both(svd[158..],20);Both(svd[166..],2048);
        var payload=image.AsSpan(20*2352+user,2048);Record(payload,0,2,[0]);Record(payload[34..],0,2,[1]);
        int pos=68;for(int n=0;n<4;n++)pos+=Record(payload[pos..],(uint)(40+n),0,Encoding.BigEndianUnicode.GetBytes("F"+n));
        for(int n=0;n<64;n++)SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(n*2352,2352));
        return image;
    }
    private static int Record(Span<byte> bytes,uint lba,byte flags,byte[] name)
    {
        int size=33+name.Length+(name.Length%2==0?1:0);bytes[0]=(byte)size;Both(bytes[2..],lba);Both(bytes[10..],2048);
        bytes[25]=flags;bytes[28]=1;bytes[31]=1;bytes[32]=(byte)name.Length;name.CopyTo(bytes[33..]);return size;
    }
    private static void Both(Span<byte> bytes,uint value){BinaryPrimitives.WriteUInt32LittleEndian(bytes,value);BinaryPrimitives.WriteUInt32BigEndian(bytes[4..],value);}
}
