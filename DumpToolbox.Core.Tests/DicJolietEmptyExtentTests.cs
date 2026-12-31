using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicJolietEmptyExtentTests
{
    [Fact]
    public async Task EscapedZeroLengthHostNameDoesNotBecomeAnExtraJolietAlias()
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var image=EmptyAddressImage();image.AsSpan(20*2048+68,2048-68).Clear();
            Record(image.AsSpan(20*2048+68),1001,0,false,Encoding.ASCII.GetBytes("ICON.;1"));
            string path=Path.Combine(root,"skeleton.iso"),log=Path.Combine(root,"disc_volDesc.txt"),sources=Path.Combine(root,"files");Directory.CreateDirectory(sources);
            File.WriteAllBytes(Path.Combine(sources,DiscExtractionHostNames.Encode("Icon.")),[]);File.WriteAllBytes(path,image);
            File.WriteAllText(log,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 40\nPath Table Size: 10\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            var entry=new SkeletonContentEntry("/ICON.",1001,0,null,null,IsoOriginalPath:"/ICON.");
            var inspection=new SkeletonInspectionResult(path,log,SkeletonImageKind.Cooked2048,2048,0,40,[entry],"TEST",1,0,SkeletonSourceKind.DiscImageCreator);
            var update=await new DicLogImportService().ApplyMatchedJolietNamesAsync(inspection,new Dictionary<string,SkeletonSourceMatch>(),sources);
            Assert.True(update.Updated,string.Join(" | ",update.Warnings));
            var generated=File.ReadAllBytes(path);int record=21*2048+68,len=generated[record];
            Assert.Equal("Icon.;1",Encoding.BigEndianUnicode.GetString(generated,record+33,generated[record+32]),ignoreCase:true);
            Assert.Equal(0,generated[record+len]);
            Assert.DoesNotContain(update.Warnings,w=>w.Contains("supplementary-only zero-length file name"));
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchPrimaryVersionPolicySurvivesMatchedNameReconstruction(bool versioned)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        string ini=JolietNamingRuleService.ExternalFilePath;byte[]? prior=File.Exists(ini)?File.ReadAllBytes(ini):null;
        try
        {
            File.WriteAllText(ini,"[Joliet-Naming]\nEnabled=true\n[Profile001]\nName=Nero\nApplicationContains=NERO\nMethods=All\nFileVersioning=MatchPrimary\n");
            var image=EmptyAddressImage();Encoding.ASCII.GetBytes("NERO BURNING ROM").CopyTo(image,16*2048+574);
            image.AsSpan(20*2048+68,2048-68).Clear();Record(image.AsSpan(20*2048+68),30,3,false,Encoding.ASCII.GetBytes("FILE.TXT"+(versioned?";1":"")));
            string path=Path.Combine(root,"skeleton.iso"),log=Path.Combine(root,"disc_volDesc.txt"),sources=Path.Combine(root,"files");Directory.CreateDirectory(sources);File.WriteAllText(Path.Combine(sources,"File.txt"),"abc");File.WriteAllBytes(path,image);
            File.WriteAllText(log,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 40\nPath Table Size: 10\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            var entry=new SkeletonContentEntry("/FILE.TXT",30,3,null,null,RequiresSource:true,IsoOriginalPath:"/FILE.TXT");
            var inspection=new SkeletonInspectionResult(path,log,SkeletonImageKind.Cooked2048,2048,0,40,[entry],"TEST",1,0,SkeletonSourceKind.DiscImageCreator);
            var matches=await new SkeletonResurrectionService().MatchSourcesAsync(inspection,sources,true);
            var update=await new DicLogImportService().ApplyMatchedJolietNamesAsync(inspection,matches,sources);
            Assert.True(update.Updated,string.Join(" | ",update.Warnings));
            var generated=File.ReadAllBytes(path);int record=21*2048+68;
            Assert.Equal("File.txt"+(versioned?";1":""),Encoding.BigEndianUnicode.GetString(generated,record+33,generated[record+32]));
        }
        finally{if(prior is null)File.Delete(ini);else File.WriteAllBytes(ini,prior);Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrimaryNamesArePreviewOnlyHypothesesForUnresolvedAliases(bool versions)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var image=EmptyAddressImage();
            Record(image.AsSpan(20*2048+68),30,3,false,Encoding.ASCII.GetBytes("ALIAS~1.TXT;1"));
            string path=Path.Combine(root,"skeleton.iso"),log=Path.Combine(root,"disc_volDesc.txt"),files=Path.Combine(root,"files");
            File.WriteAllBytes(path,image);Directory.CreateDirectory(Path.Combine(files,"Unrelated empty folder"));
            File.WriteAllText(log,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 40\nPath Table Size: 10\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            var entry=new SkeletonContentEntry("/ALIAS~1.TXT",30,3,null,null,RequiresSource:true,IsoOriginalPath:"/ALIAS~1.TXT");
            var i=new SkeletonInspectionResult(path,log,SkeletonImageKind.Cooked2048,2048,0,40,[entry],"TEST",1,0,SkeletonSourceKind.DiscImageCreator);
            var service=new DicLogImportService();var matches=new Dictionary<string,SkeletonSourceMatch>();
            var initial=await service.PreviewMatchedJolietNamesAsync(i,matches,files,false);
            Assert.Equal("incomplete Joliet names",initial.Update.Strategy);
            var v=new DumpToolbox.Core.Mastering.JolietNamingVariation(DumpToolbox.Core.Mastering.JolietRecordOrdering.PreservePrimaryRecordOrder,DumpToolbox.Core.Mastering.JolietPathTableOrdering.PreservePrimaryDirectoryOrder,versions,DumpToolbox.Core.Mastering.JolietNameShortening.Preserve,false,UsePrimaryIsoNames:true);
            var preview=await service.PreviewMatchedJolietVariationAsync(i,matches,files,false,v);
            Assert.True(preview.Update.Updated,string.Join(" | ",preview.Update.Warnings));
            Assert.Contains(preview.Update.Warnings,w=>w.Contains("JOLIET HYPOTHESIS"));
            Assert.Equal(image,File.ReadAllBytes(path));
            string candidate=Path.Combine(root,"candidate.iso");await service.MaterializeJolietPreviewAsync(path,candidate,preview);
            var generated=File.ReadAllBytes(candidate);
            Assert.True(generated.AsSpan(21*2048,2048).IndexOf(Encoding.BigEndianUnicode.GetBytes("ALIAS~1.TXT"+(versions?";1":"")))>=0);
            Assert.True(generated.AsSpan(21*2048,2048).IndexOf(Encoding.BigEndianUnicode.GetBytes("Unrelated empty folder"))<0);
            foreach(int lba in new[]{16,19,20,24})Assert.Equal(image.AsSpan(lba*2048,2048).ToArray(),generated.AsSpan(lba*2048,2048).ToArray());
            Assert.Empty(matches);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>service.ApplyMatchedJolietNamesAsync(i,matches,files,false,namingVariation:v));
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public async Task JolietUsesTheLoggedPrimaryBytesForAnEmptyFilesAddress()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = EmptyAddressImage();
            string path = Path.Combine(root, "skeleton.iso"), files = Path.Combine(root, "files"); File.WriteAllBytes(path, image); Directory.CreateDirectory(files); File.WriteAllBytes(Path.Combine(files, "ZERO.TXT"), []);
            string volumeLog = Path.Combine(root, "disc_volDesc.txt");
            File.WriteAllText(volumeLog, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 40\nPath Table Size: 10\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\nLength of Directory Identifier: 1\nLength of Extended Attribute Record: 0\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: 1000\nData Length: 0\nFile Flags: 0\nLength of File Identifier: 10\nFile Identifier: ZERO.TXT;1\nFullPath: \\ZERO.TXT\n");
            var entry = new SkeletonContentEntry("/ZERO.TXT", 1000, 0, null, null, IsoOriginalPath: "/ZERO.TXT", IsoRecordExtentLba: 1000);
            var inspection = new SkeletonInspectionResult(path, volumeLog, SkeletonImageKind.Cooked2048, 2048, 0, 40, [entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator)
                { DicExactMainInfoLbas = new HashSet<long> { 20 } };
            var importer = new DicLogImportService(); var preview = await importer.PreviewMatchedJolietNamesAsync(inspection, new Dictionary<string, SkeletonSourceMatch>(), files, false);
            Assert.True(preview.Update.Updated);
            string result = Path.Combine(root, "candidate.iso"); await importer.MaterializeJolietPreviewAsync(path, result, preview);
            var rebuilt = File.ReadAllBytes(result); int directory = (int)BinaryPrimitives.ReadUInt32LittleEndian(rebuilt.AsSpan(17 * 2048 + 158)) * 2048;
            int records = 0;
            for (int offset = directory; rebuilt[offset] > 0; offset += rebuilt[offset])
                if (rebuilt[offset + 32] > 1 && (rebuilt[offset + 25] & 2) == 0) { Assert.Equal(1001u, BinaryPrimitives.ReadUInt32LittleEndian(rebuilt.AsSpan(offset + 2))); records++; }
            Assert.Equal(1, records);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ImportKeepsDistinctEmptyFilesDespiteTheirSharedDummyExtent()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var log = new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 40\nLength of Directory Record: 34\nLocation of Extent: 20\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n");
            log.Append("Path Table Size: 10\nLocation of Occurrence of Path Table: 18\n========== LBA[000018, 0x00012]: Path Table Record ==========\nLength of Directory Identifier: 1\nLength of Extended Attribute Record: 0\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            foreach (string name in new[] { "A.TXT", "B.TXT" }) log.Append($"\n========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 42\nLocation of Extent: 1000\nData Length: 0\nFile Flags: 0\nLength of File Identifier: 7\nFile Identifier: {name};1\nFullPath: \\{name}\n");
            log.Append("\nLength of Directory Record: 36\nExtended Attribute Record Length: 1\nLocation of Extent: 30\nData Length: 1\nFile Flags: 0\nLength of File Identifier: 0\nFile Identifier: \nFullPath: \\\n");
            File.WriteAllText(Path.Combine(root, "disc_volDesc.txt"), log.ToString());
            File.WriteAllText(Path.Combine(root, "disc.cue"), "FILE \"disc.bin\" BINARY\n  TRACK 01 MODE1/2352\n    INDEX 01 00:00:00\n");
            File.WriteAllText(Path.Combine(root, "disc.dat"), "<datafile><game name=\"test\"><rom name=\"disc.bin\" size=\"94080\" crc=\"12345678\" md5=\"00000000000000000000000000000000\" sha1=\"0000000000000000000000000000000000000000\" /></game></datafile>");
            var imported = await new DicLogImportService().ImportAsync(root);
            Assert.Equal(2, imported.Inspection.Entries.Count(e => e.DataLength == 0 && !e.IsSpecial));
            Assert.DoesNotContain(imported.Inspection.Entries, e => e.DataLength == 1 && !e.IsSpecial);
        }
        finally { Directory.Delete(root, true); }
    }

    static byte[] EmptyAddressImage()
    {
            var image = new byte[40 * 2048];
            var pvd = image.AsSpan(16 * 2048, 2048); pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
            Both32(pvd[80..88], 40); Both32(pvd[132..140], 10); BinaryPrimitives.WriteUInt32LittleEndian(pvd[140..], 19); BinaryPrimitives.WriteUInt32BigEndian(pvd[148..], 24);
            pvd[129] = 8; pvd[130] = 8; Record(pvd[156..], 20, 2048, true, [0]);
            var svd = image.AsSpan(17 * 2048, 2048); pvd.CopyTo(svd); svd[0] = 2; "%/E"u8.CopyTo(svd[88..]);
            BinaryPrimitives.WriteUInt32LittleEndian(svd[140..], 22); BinaryPrimitives.WriteUInt32BigEndian(svd[148..], 23); Record(svd[156..], 21, 2048, true, [0]);
            foreach (int lba in new[] { 19, 24 })
            {
                var table = image.AsSpan(lba * 2048, 2048); table[0] = 1;
                if (lba == 19) { BinaryPrimitives.WriteUInt32LittleEndian(table[2..], 20); table[6] = 1; }
                else { BinaryPrimitives.WriteUInt32BigEndian(table[2..], 20); table[7] = 1; }
            }
            int pos = 20 * 2048;
            pos += Record(image.AsSpan(pos), 20, 2048, true, [0]); pos += Record(image.AsSpan(pos), 20, 2048, true, [1]);
            Record(image.AsSpan(pos), 1001, 0, false, Encoding.ASCII.GetBytes("ZERO.TXT;1"));
        return image;
    }

    static void Both32(Span<byte> bytes, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    static int Record(Span<byte> bytes, uint extent, uint length, bool directory, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); bytes[..size].Clear(); bytes[0] = (byte)size;
        Both32(bytes[2..10], extent); Both32(bytes[10..18], length); bytes[25] = directory ? (byte)2 : (byte)0;
        bytes[28] = 1; bytes[31] = 1; bytes[32] = (byte)name.Length; name.CopyTo(bytes[33..]); return size;
    }
}
