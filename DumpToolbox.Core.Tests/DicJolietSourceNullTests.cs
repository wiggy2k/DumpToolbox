using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;
using static DumpToolbox.Core.Tests.DicJolietPrimaryExtentTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietSourceNullTests
{
    [Theory]
    [InlineData(1, "direct")][InlineData(2, "shared")]
    [InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "no-strong")][InlineData(2, "not-supplied")]
    [InlineData(1, "image-donor")][InlineData(2, "missing")]
    [InlineData(1, "trimmed-match")][InlineData(2, "trimmed-match")]
    [InlineData(1, "encoded-match")][InlineData(2, "encoded-match")]
    [InlineData(1, "casefold-table")][InlineData(2, "casefold-table-shared")]
    [InlineData(1, "casefold-table-md5")]
    public async Task ExplicitEscapedSourceNullRequiresEveryHash(int mode, string fault)
    {
        string dir=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try
        {
            var pages=Pages(false);var expected=Pages(false);
            void NullFile(byte[][] p,char suffix)
            {
                var sector=p[34];sector.AsSpan(68).Clear();
                Record(sector.AsSpan(68),50,4,false,Encoding.BigEndianUnicode.GetBytes("A.bin"+suffix+";1"));
            }
            NullFile(pages,'_');NullFile(expected,'\0');
            bool independent=fault.StartsWith("casefold-table",StringComparison.Ordinal);
            if(independent)
            {
                void Tables(byte[][] p,bool folded)
                {
                    foreach(bool big in new[]{false,true})
                    {
                        byte[] table=p[big?26:24];table.AsSpan().Clear();int at=0;
                        void Add(string name,uint extent)
                        {
                            byte[] id=name.Length==0?[0]:Encoding.BigEndianUnicode.GetBytes(name);table[at]=(byte)id.Length;
                            if(big){System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(at+2),extent);System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(at+6),1);}
                            else{System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at+2),extent);System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(at+6),1);}
                            id.CopyTo(table,at+8);at+=8+id.Length+(id.Length&1);
                        }
                        Add("",29);if(folded){Add("white_black",32);Add("White_maroon",34);}else{Add("White_maroon",34);Add("white_black",32);}
                    }
                    p[29].AsSpan(68).Clear();int position=68;
                    position+=Record(p[29].AsSpan(position),34,2048,true,Encoding.BigEndianUnicode.GetBytes("White_maroon"));
                    Record(p[29].AsSpan(position),32,2048,true,Encoding.BigEndianUnicode.GetBytes("white_black"));
                }
                Tables(pages,false);Tables(expected,true);
            }
            string image=Path.Combine(dir,"image.bin"),target=Path.Combine(dir,"target.bin"),main=Path.Combine(dir,"disc_mainInfo.txt"),log=Path.Combine(dir,"disc_volDesc.txt"),sources=Path.Combine(dir,"sources");
            byte[] initial=Raw(pages,mode),final=Raw(expected,mode);File.WriteAllBytes(image,initial);File.WriteAllBytes(target,final);
            var text=new StringBuilder("========== Check Volume Descriptor ==========\n");foreach(int l in new[]{16,17,20,22,28,31,33})Dump(text,l,pages[l]);File.WriteAllText(main,text.ToString());
            File.WriteAllText(log,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 96\nPath Table Size: 42\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n");
            File.AppendAllText(log,"========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach(var n in new[]{("\0",28),("WHITE_01",31),("WHITE_02",33)})File.AppendAllText(log,$"Length of Directory Identifier: {n.Item1.Length}\nLength of Extended Attribute Record: 0\nPosition of Extent: {n.Item2}\nNumber of Upper Directory: 1\nDirectory Identifier: {n.Item1}\n\n");
            var entries=new List<SkeletonContentEntry>();var matches=new Dictionary<string,SkeletonSourceMatch>();
            foreach(var f in new[]{("WHITE_01","white_maroon",50,4),("WHITE_02","white_black",51,5)})
            {
                string folder=independent&&f.Item3==50?"White_maroon":f.Item2;
                string name=f.Item3==50?"A.bin\0":"A.bin",relative=folder+"/"+name;
                string path=Path.Combine(sources,folder,DiscExtractionHostNames.Encode(name));Directory.CreateDirectory(Path.GetDirectoryName(path)!);byte[] bytes=Enumerable.Repeat((byte)f.Item3,f.Item4).ToArray();File.WriteAllBytes(path,bytes);File.SetLastWriteTimeUtc(path,new DateTime(1998,1,1,0,0,0,DateTimeKind.Utc));
                var e=new SkeletonContentEntry("/"+f.Item1+"/A.BIN",(uint)f.Item3,f.Item4,Convert.ToHexString(SHA1.HashData(bytes)),null,RequiresSource:true,RecordingTime:new(1998,1,1,0,0,0,TimeSpan.Zero),IsoOriginalPath:"/"+f.Item1+"/A.BIN");entries.Add(e);matches[e.Path]=new(e,path,"",false,"Joliet collision alias -> DIC primary ISO9660 record + exact unique size",relative);
            }
            if(fault=="not-supplied"){var m=matches.Values.First();string plain=Path.Combine(Path.GetDirectoryName(m.SourcePath)!,"A.bin");File.Move(m.SourcePath,plain);matches[m.Entry.Path]=m with{SourcePath=plain};}
            if(fault=="trimmed-match"){var m=matches.Values.First();matches[m.Entry.Path]=m with{SourceRelativePath="white_maroon/A.bin"};}
            if(fault=="encoded-match"){var m=matches.Values.First();matches[m.Entry.Path]=m with{SourceRelativePath="white_maroon/"+DiscExtractionHostNames.Encode("A.bin\0")};}
            if(fault=="image-donor"){var m=matches.Values.First();matches[m.Entry.Path]=m with{SourceImageLba=50};}
            if(fault=="missing")matches.Remove(matches.Keys.First());
            var hashes=await new HashCalculationService().CalculateAsync(target,new());
            var i=new SkeletonInspectionResult(image,log,SkeletonImageKind.Raw2352,2352,0,96,entries,"",0,0,SkeletonSourceKind.DiscImageCreator,CompanionPaths:[main]){ExpectedImageCrc32=hashes.Hashes["CRC32"],ExpectedImageMd5=fault=="md5"?new string('0',32):hashes.Hashes["MD5"],ExpectedImageSha1=fault=="sha1"?new string('0',40):hashes.Hashes["SHA-1"]};
            if(fault=="no-strong")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};
            if(fault=="casefold-table-md5")i=i with{ExpectedImageMd5=new string('0',32)};
            var current=new DicJolietNameUpdateResult(true,2,0,2,"ordinary sources",[]){RecordOrdering=JolietRecordOrdering.CaseSensitiveUcs2Identifier,PathTableOrdering=JolietPathTableOrdering.CaseInsensitiveUcs2Identifier};
            if(independent)current=current with{PathTableOrdering=JolietPathTableOrdering.CaseSensitiveUcs2Identifier};
            var baseline=await new HashCalculationService().CalculateAsync(image,new());
            bool matched=fault is "shared" or "casefold-table-shared"?await new DicRebuildRecoveryService().TryRecoverAsync(i,new(image,2,0,initial.Length),matches,sources,current,false,baseline)==true:await new DicJolietSourceNullRecoveryService().TryRecoverAsync(i,image,matches,sources,current,baseline) is not null;
            Assert.Equal(fault is "direct" or "shared" or "trimmed-match" or "encoded-match" or "casefold-table" or "casefold-table-shared",matched);Assert.Equal(matched?final:initial,File.ReadAllBytes(image));
        }
        finally{Directory.Delete(dir,true);}
    }

    [Theory]
    [InlineData("name.bin\0",false,"name.bin\0")]
    [InlineData("name.bin\0",true,"name.bin_")]
    [InlineData("na\0me.bin",false,"na_me.bin")]
    [InlineData("name.bin\n",false,"name.bin_")]
    public void NullPolicyIsExplicitAndLimitedToTheFileSuffix(string name,bool directory,string expected)
    {
        var v=new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveUcs2Identifier,JolietPathTableOrdering.CaseInsensitiveUcs2Identifier,true,JolietNameShortening.Preserve,false,PreserveSourceNullSuffix:true);
        Assert.Equal(expected,DicLogImportService.NormalizeJolietName(name,directory,v));
        Assert.DoesNotContain('\0',DicLogImportService.NormalizeJolietName(name,directory));
    }
}
