using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietRockRidgeCombinationTests
{
    [Theory]
    [InlineData(1, "match")]
    [InlineData(2, "match")]
    [InlineData(1, "md5")]
    [InlineData(2, "sha1")]
    [InlineData(1, "protected continuation")]
    public async Task VersionOmissionAndLoggedContinuationCommitTogetherOnlyAfterAllHashesMatch(int mode,string obstacle)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string image=Path.Combine(root,"baseline.bin"),sources=Path.Combine(root,"files"),main=Path.Combine(root,"disc_mainInfo.txt"),log=Path.Combine(root,"disc_volDesc.txt");Directory.CreateDirectory(sources);
            var pages=Enumerable.Range(0,80).Select(_=>new byte[2048]).ToArray();
            foreach(int lba in new[]{16,17})
            {
                var d=pages[lba];d[0]=(byte)(lba==16?1:2);"CD001"u8.CopyTo(d.AsSpan(1));d[6]=1;
                Both(d.AsSpan(80),80);Both(d.AsSpan(132),10);d[120]=d[123]=d[124]=d[127]=1;d[129]=d[130]=8;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140),lba==16?19u:23u);BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148),lba==16?21u:24u);
                DicJolietPrimaryExtentTests.Record(d.AsSpan(156),lba==16?20u:25u,2048,true,[0]);if(lba==17)"%/@"u8.CopyTo(d.AsSpan(88));
            }
            pages[18][0]=255;"CD001"u8.CopyTo(pages[18].AsSpan(1));pages[18][6]=1;
            foreach(int lba in new[]{19,21}){pages[lba][0]=1;if(lba==19){BinaryPrimitives.WriteUInt32LittleEndian(pages[lba].AsSpan(2),20);pages[lba][6]=1;}else{BinaryPrimitives.WriteUInt32BigEndian(pages[lba].AsSpan(2),20);pages[lba][7]=1;}}
            var directory=pages[20];DicJolietPrimaryExtentTests.Record(directory,20,2048,true,[0]);directory[0]=69;
            new byte[]{(byte)'S',(byte)'P',7,1,0xBE,0xEF,0}.CopyTo(directory,34);directory[41]=(byte)'C';directory[42]=(byte)'E';directory[43]=28;directory[44]=1;
            Both(directory.AsSpan(45),32);Both(directory.AsSpan(53),0);Both(directory.AsSpan(61),(uint)DicRockRidgeRecovery.ExtensionReference().Length);
            int p=69;p+=DicJolietPrimaryExtentTests.Record(directory.AsSpan(p),20,2048,true,[1]);DicJolietPrimaryExtentTests.Record(directory.AsSpan(p),50,4,false,"FRIENDLY.BIN;1"u8.ToArray());
            string file=Path.Combine(sources,"Friendly Name.bin");File.WriteAllBytes(file,[4,3,2,1]);new byte[]{4,3,2,1}.CopyTo(pages[50],0);
            File.WriteAllBytes(image,DicJolietPrimaryExtentTests.Raw(pages,mode));
            var dump=new StringBuilder();foreach(int lba in new[]{16,17,19,20,21})DicJolietPrimaryExtentTests.Dump(dump,lba,pages[lba]);File.WriteAllText(main,dump.ToString());
            File.WriteAllText(log,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 80\nPath Table Size: 10\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            var entry=new SkeletonContentEntry("/FRIENDLY.BIN",50,4,null,null,RequiresSource:true,IsoOriginalPath:"/FRIENDLY.BIN");
            var matches=new Dictionary<string,SkeletonSourceMatch>{{entry.Path,new(entry,file,"",false,"Joliet path -> DIC primary ISO9660 record + exact size","Friendly Name.bin")}};
            var inspection=new SkeletonInspectionResult(image,log,SkeletonImageKind.Raw2352,2352,0,80,[entry],"",1,0,SkeletonSourceKind.DiscImageCreator,CompanionPaths:[main],DicExactMainInfoLbas:new HashSet<long>{20});
            var importer=new DicLogImportService();var policy=new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveUcs2Identifier,JolietPathTableOrdering.CaseSensitiveUcs2Identifier,true,JolietNameShortening.Preserve,false);
            var initial=await importer.PreviewMatchedJolietVariationAsync(inspection,matches,sources,false,policy);Assert.True(initial.Update.Updated,string.Join(" | ",initial.Update.Warnings));
            var before=File.ReadAllBytes(image);foreach(var patch in initial.Patches)patch.Replacement.CopyTo(before,(int)patch.Offset);File.WriteAllBytes(image,before);
            var versionless=await importer.PreviewMatchedJolietVariationAsync(inspection,matches,sources,false,policy with{AppendFileVersionSuffix=false});Assert.NotEmpty(versionless.Patches);
            var expected=(byte[])before.Clone();foreach(var patch in versionless.Patches)patch.Replacement.CopyTo(expected,(int)patch.Offset);
            byte[] extension=new byte[2048];DicRockRidgeRecovery.ExtensionReference().CopyTo(extension,0);byte[] sector=new byte[2352];
            if(mode==1)SkeletonResurrectionService.BuildMode1Sector(32,extension,sector);else SkeletonResurrectionService.BuildMode2Form1Sector(32,extension,0,0,8,0,sector);
            sector.CopyTo(expected,32*2352);string target=Path.Combine(root,"target.bin");File.WriteAllBytes(target,expected);
            var hasher=new HashCalculationService();var wanted=await hasher.CalculateAsync(target,new());var baseline=await hasher.CalculateAsync(image,new());
            inspection=inspection with{ExpectedImageCrc32=wanted.Hashes["CRC32"],ExpectedImageMd5=obstacle=="md5"?new string('0',32):wanted.Hashes["MD5"],ExpectedImageSha1=obstacle=="sha1"?new string('0',40):wanted.Hashes["SHA-1"]};
            if(obstacle=="protected continuation")inspection=inspection with{DicExactMainInfoLbas=new HashSet<long>{20,32}};
            var accepted=await new DicJolietVersionSuffixRecoveryService().TryRecoverAsync(inspection,image,matches,sources,initial.Update,baseline);
            Assert.Equal(obstacle=="match",accepted is not null);Assert.Equal(obstacle=="match"?expected:before,File.ReadAllBytes(image));Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));
        }
        finally{Directory.Delete(root,true);}
    }
    static void Both(Span<byte> span,uint value){BinaryPrimitives.WriteUInt32LittleEndian(span,value);BinaryPrimitives.WriteUInt32BigEndian(span[4..],value);}
}
