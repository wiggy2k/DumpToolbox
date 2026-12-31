using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;
using static DumpToolbox.Core.Tests.DicJolietPrimaryExtentTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietStemTableLayoutTests
{
    [Theory]
    [InlineData(1, "direct")][InlineData(2, "direct")][InlineData(1, "shared")]
    [InlineData(2, "shared")][InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "no-strong")][InlineData(2, "image-source")]
    [InlineData(1, "generated")][InlineData(2, "length")]
    [InlineData(1, "missing")][InlineData(2, "capture")]
    [InlineData(1, "base")][InlineData(2, "kind")][InlineData(1, "not-updated")]
    public async Task IndependentStemTableAndPlacementRequireAllHashes(int mode, string fault)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var pages=Build(false);var expected=Build(true);byte[] initial=Raw(pages,mode),targetBytes=Raw(expected,mode);
            string image=Path.Combine(root,"image.bin"),target=Path.Combine(root,"target.bin"),main=Path.Combine(root,"disc_mainInfo.txt"),log=Path.Combine(root,"disc_volDesc.txt"),sources=Path.Combine(root,"sources");
            File.WriteAllBytes(image,initial);File.WriteAllBytes(target,targetBytes);
            var text=new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach(int lba in new[]{16,17,20,22,28,31,33})Dump(text,lba,pages[lba]);
            if(fault=="capture")Dump(text,41,pages[41]);
            File.WriteAllText(main,text.ToString());
            File.WriteAllText(log,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 96\nPath Table Size: 42\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n");
            File.AppendAllText(log,"========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach(var node in new[]{("\0",28),("WHITE_01",31),("WHITE_02",33)})File.AppendAllText(log,$"Length of Directory Identifier: {node.Item1.Length}\nLength of Extended Attribute Record: 0\nPosition of Extent: {node.Item2}\nNumber of Upper Directory: 1\nDirectory Identifier: {node.Item1}\n\n");
            var entries=new List<SkeletonContentEntry>();var matches=new Dictionary<string,SkeletonSourceMatch>();
            foreach(var f in new[]{("WHITE_01","White_maroon","same.z",80,4),("WHITE_01","White_maroon","same.a",81,5),("WHITE_02","white_black","B.bin",82,6)})
            {
                string relative=f.Item2+"/"+f.Item3,path=Path.Combine(sources,f.Item2,f.Item3);Directory.CreateDirectory(Path.GetDirectoryName(path)!);byte[] bytes=Enumerable.Repeat((byte)f.Item4,f.Item5).ToArray();File.WriteAllBytes(path,bytes);File.SetLastWriteTimeUtc(path,new DateTime(1998,1,1,0,0,0,DateTimeKind.Utc));
                string native="/"+f.Item1+"/"+f.Item3.ToUpperInvariant();var e=new SkeletonContentEntry(native,(uint)f.Item4,f.Item5,Convert.ToHexString(SHA1.HashData(bytes)),null,RequiresSource:true,RecordingTime:new(1998,1,1,0,0,0,TimeSpan.Zero),IsoOriginalPath:native);entries.Add(e);matches[e.Path]=new(e,path,"",false,"Joliet collision alias -> DIC primary ISO9660 record + exact unique size",relative);
            }
            var first=matches.Values.First();
            if(fault=="image-source")matches[first.Entry.Path]=first with{SourceImageLba=80};
            if(fault=="generated")matches[first.Entry.Path]=first with{GeneratedPayload=[1,2,3,4]};
            if(fault=="length")File.AppendAllText(first.SourcePath,"x");
            if(fault=="missing")matches.Remove(first.Entry.Path);
            var hashes=await new HashCalculationService().CalculateAsync(target,new());
            var i=new SkeletonInspectionResult(image,log,SkeletonImageKind.Raw2352,2352,0,96,entries,"",0,0,SkeletonSourceKind.DiscImageCreator,CompanionPaths:[main]){ExpectedImageCrc32=hashes.Hashes["CRC32"],ExpectedImageMd5=fault=="md5"?new string('0',32):hashes.Hashes["MD5"],ExpectedImageSha1=fault=="sha1"?new string('0',40):hashes.Hashes["SHA-1"]};
            if(fault=="no-strong")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};
            if(fault=="base")i=i with{BaseLba=1};if(fault=="kind")i=i with{SourceKind=SkeletonSourceKind.Redumper};
            var current=new DicJolietNameUpdateResult(fault!="not-updated",3,0,3,"ordinary files",[]){RecordOrdering=JolietRecordOrdering.CaseSensitiveUcs2Identifier,PathTableOrdering=JolietPathTableOrdering.CaseInsensitiveUcs2Identifier};
            var baseline=await new HashCalculationService().CalculateAsync(image,new());
            bool good=fault=="shared"?await new DicRebuildRecoveryService().TryRecoverAsync(i,new(image,3,0,initial.Length),matches,sources,current,false,baseline)==true:await new DicJolietStemTableLayoutRecoveryService().TryRecoverAsync(i,image,matches,sources,current,baseline) is not null;
            Assert.Equal(fault is "direct" or "shared",good);Assert.Equal(good?targetBytes:initial,File.ReadAllBytes(image));
        }
        finally{Directory.Delete(root,true);}
    }

    // Independent bytes: native record ties are Z then A; target stems retain
    // those ties while the case-sensitive table also changes directory placement.
    private static byte[][] Build(bool target)
    {
        var p=Pages(false,false);foreach(int lba in new[]{29,32,34,40,41,42,31,33})p[lba].AsSpan().Clear();
        Record(p[17].AsSpan(156),40,2048,true,[0]);
        int at=Record(p[31],31,2048,true,[0]);at+=Record(p[31].AsSpan(at),28,2048,true,[1]);at+=Record(p[31].AsSpan(at),80,4,false,"SAME.Z;1"u8.ToArray());Record(p[31].AsSpan(at),81,5,false,"SAME.A;1"u8.ToArray());
        at=Record(p[33],33,2048,true,[0]);at+=Record(p[33].AsSpan(at),28,2048,true,[1]);Record(p[33].AsSpan(at),82,6,false,"B.BIN;1"u8.ToArray());
        uint maroon=target?41u:42u,black=target?42u:41u;
        foreach(bool big in new[]{false,true})
        {
            byte[] table=p[big?26:24];table.AsSpan().Clear();at=0;
            void Add(string name,uint extent){byte[] id=name.Length==0?[0]:Encoding.BigEndianUnicode.GetBytes(name);table[at]=(byte)id.Length;if(big){BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(at+2),extent);BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(at+6),1);}else{BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at+2),extent);BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(at+6),1);}id.CopyTo(table,at+8);at+=8+id.Length+(id.Length&1);}
            Add("",40);if(target){Add("White_maroon",maroon);Add("white_black",black);}else{Add("white_black",black);Add("White_maroon",maroon);}
        }
        at=Record(p[40],40,2048,true,[0]);at+=Record(p[40].AsSpan(at),40,2048,true,[1]);at+=Record(p[40].AsSpan(at),maroon,2048,true,Encoding.BigEndianUnicode.GetBytes("White_maroon"));Record(p[40].AsSpan(at),black,2048,true,Encoding.BigEndianUnicode.GetBytes("white_black"));
        at=Record(p[maroon],maroon,2048,true,[0]);at+=Record(p[maroon].AsSpan(at),40,2048,true,[1]);if(target){at+=Record(p[maroon].AsSpan(at),80,4,false,Encoding.BigEndianUnicode.GetBytes("same.z;1"));Record(p[maroon].AsSpan(at),81,5,false,Encoding.BigEndianUnicode.GetBytes("same.a;1"));}else{at+=Record(p[maroon].AsSpan(at),81,5,false,Encoding.BigEndianUnicode.GetBytes("same.a;1"));Record(p[maroon].AsSpan(at),80,4,false,Encoding.BigEndianUnicode.GetBytes("same.z;1"));}
        at=Record(p[black],black,2048,true,[0]);at+=Record(p[black].AsSpan(at),40,2048,true,[1]);Record(p[black].AsSpan(at),82,6,false,Encoding.BigEndianUnicode.GetBytes("B.bin;1"));
        Array.Fill(p[80],(byte)80,0,4);Array.Fill(p[81],(byte)81,0,5);Array.Fill(p[82],(byte)82,0,6);return p;
    }
}
