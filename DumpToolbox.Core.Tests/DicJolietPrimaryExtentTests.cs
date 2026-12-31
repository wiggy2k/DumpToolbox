using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietPrimaryExtentTests
{
    [Theory]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "direct")][InlineData(2, "direct")]
    [InlineData(1, "ordinal-table")][InlineData(2, "ordinal-table")]
    [InlineData(1, "md5")][InlineData(2, "sha1")]
    [InlineData(1, "capture")][InlineData(2, "missing")]
    [InlineData(1, "source")][InlineData(2, "unknown-native")]
    [InlineData(1, "framing")][InlineData(2, "redumper")]
    [InlineData(1, "crc")][InlineData(2, "no-strong")]
    [InlineData(1, "size")][InlineData(2, "record-policy")]
    [InlineData(1, "no-marker")][InlineData(2, "table-policy")]
    public async Task CompleteNativeNumberingKeepsSortedRecordsAndSourceOwnership(int mode, string fault)
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try
        {
            string path=Path.Combine(dir,"baseline.bin"),expected=Path.Combine(dir,"expected.bin"),sources=Path.Combine(dir,"sources"),main=Path.Combine(dir,"disc_mainInfo.txt"),log=Path.Combine(dir,"disc_volDesc.txt");
            var pages=Pages(false,fault!="no-marker");var targetPages=Pages(true,fault!="no-marker");var image=Raw(pages,mode);var target=Raw(targetPages,mode);File.WriteAllBytes(path,image);File.WriteAllBytes(expected,target);
            var text=new StringBuilder("========== Check Volume Descriptor ==========\n");foreach(int l in new[]{16,17,20,22,28,31,33})Dump(text,l,pages[l]);File.WriteAllText(main,text.ToString());
            File.WriteAllText(log,"========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 96\nPath Table Size: 42\nLocation of Occurrence of Path Table: 20\nLength of Directory Record: 34\nLocation of Extent: 28\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n");
            File.AppendAllText(log,"========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach(var node in new[]{(Name:"\0",Lba:28),(Name:"WHITE_01",Lba:31),(Name:"WHITE_02",Lba:33)})File.AppendAllText(log,$"Length of Directory Identifier: {node.Name.Length}\nLength of Extended Attribute Record: 0\nPosition of Extent: {node.Lba}\nNumber of Upper Directory: 1\nDirectory Identifier: {node.Name}\n\n");
            var entries=new List<SkeletonContentEntry>();var matches=new Dictionary<string,SkeletonSourceMatch>();
            foreach(var f in new[]{(Primary:"WHITE_01",Source:"white_maroon",Lba:50u,Length:4),(Primary:"WHITE_02",Source:"white_black",Lba:51u,Length:5)})
            {
                string source=Path.Combine(sources,f.Source,"A.bin");Directory.CreateDirectory(Path.GetDirectoryName(source)!);byte[] bytes=Enumerable.Repeat((byte)f.Lba,f.Length).ToArray();File.WriteAllBytes(source,bytes);File.SetLastWriteTimeUtc(source,new DateTime(1998,1,1,0,0,0,DateTimeKind.Utc));
                var e=new SkeletonContentEntry("/"+f.Primary+"/A.BIN",f.Lba,f.Length,Convert.ToHexString(SHA1.HashData(bytes)),null,RequiresSource:true,RecordingTime:new(1998,1,1,0,0,0,TimeSpan.Zero),IsoOriginalPath:"/"+f.Primary+"/A.BIN");entries.Add(e);matches[e.Path]=new(e,source,"",false,"Joliet collision alias -> DIC primary ISO9660 record + exact unique size",f.Source+"/A.bin");
            }
            var h=await new HashCalculationService().CalculateAsync(expected,new());
            var i=new SkeletonInspectionResult(path,log,SkeletonImageKind.Raw2352,2352,0,96,entries,"",0,0,SkeletonSourceKind.DiscImageCreator,CompanionPaths:[main])
            {ExpectedImageCrc32=h.Hashes["CRC32"],ExpectedImageMd5=fault=="md5"?new string('0',32):h.Hashes["MD5"],ExpectedImageSha1=fault=="sha1"?new string('0',40):h.Hashes["SHA-1"]};
            if(fault=="capture")i=i with{DicExactMainInfoLbas=new HashSet<long>{32}};
            if(fault=="missing")matches.Remove(matches.Keys.First());
            if(fault=="source")File.WriteAllBytes(matches.Values.First().SourcePath,new byte[4]);
            if(fault=="unknown-native")i=i with{CompanionPaths=[]};
            if(fault=="framing")i=i with{NoEdcLbas=new HashSet<long>{32}};
            if(fault=="redumper")i=i with{SourceKind=SkeletonSourceKind.Redumper};
            if(fault=="crc")i=i with{ExpectedImageCrc32="00000000"};
            if(fault=="no-strong")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};
            if(fault=="size")i=i with{SectorCount=97};
            var current=new DicJolietNameUpdateResult(true,2,0,2,"ordinary sources",[]){RecordOrdering=JolietRecordOrdering.CaseSensitiveUcs2Identifier,PathTableOrdering=JolietPathTableOrdering.CaseInsensitiveUcs2Identifier};
            if(fault=="record-policy")current=current with{RecordOrdering=JolietRecordOrdering.PreservePrimaryRecordOrder};
            if(fault=="table-policy")current=current with{PathTableOrdering=JolietPathTableOrdering.PreservePrimaryDirectoryOrder};
            if(fault=="ordinal-table")current=current with{PathTableOrdering=JolietPathTableOrdering.CaseSensitiveUcs2Identifier};
            var baseline=await new HashCalculationService().CalculateAsync(path,new());var messages=new List<string>();
            var profile=JolietNamingRuleService.ResolveForInspection(i,out _,out _);
            if(fault=="shared")Assert.True(profile is null || profile.RecordOrdering is null && profile.PathTableOrdering is null,"Unexpected locked profile: "+profile);
            bool result=fault=="shared"?await new DicRebuildRecoveryService().TryRecoverAsync(i,new(path,2,0,image.Length),matches,sources,current,false,baseline,new Immediate(messages))==true:await new DicJolietPrimaryExtentRecoveryService().TryRecoverAsync(i,path,matches,sources,current,baseline,new Immediate(messages)) is not null;
            Assert.True(result==(fault is "shared" or "direct" or "ordinal-table"),string.Join(" | ",messages));Assert.Equal(result?target:image,File.ReadAllBytes(path));
        }
        finally{Directory.Delete(dir,true);}
    }
    internal static byte[][] Pages(bool correct,bool marker=true)
    {
        var p=Enumerable.Range(0,96).Select(_=>new byte[2048]).ToArray();
        var native=new[]{("",28u,(ushort)1),("WHITE_01",31u,(ushort)1),("WHITE_02",33u,(ushort)1)};
        var supp=correct?new[]{("",29u,(ushort)1),("white_maroon",32u,(ushort)1),("white_black",34u,(ushort)1)}:new[]{("",29u,(ushort)1),("white_black",32u,(ushort)1),("white_maroon",34u,(ushort)1)};
        int pn=Table(p[20],native,false,false);Table(p[22],native,true,false);int sn=Table(p[24],supp,false,true);Table(p[26],supp,true,true);
        foreach(int n in new[]{16,17}){var d=p[n];d[0]=(byte)(n==16?1:2);"CD001"u8.CopyTo(d.AsSpan(1));d[6]=1;Both(d.AsSpan(80),96);Both(d.AsSpan(132),(uint)(n==16?pn:sn));d[120]=d[123]=d[124]=d[127]=1;d[129]=d[130]=8;BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140),n==16?20u:24u);BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148),n==16?22u:26u);Record(d.AsSpan(156),n==16?28u:29u,2048,true,[0]);if(n==17)"%/@"u8.CopyTo(d.AsSpan(88));}
        p[18][0]=255;"CD001"u8.CopyTo(p[18].AsSpan(1));p[18][6]=1;
        if(marker)"XCD322.9.001"u8.CopyTo(p[16].AsSpan(883+500));
        foreach(var node in native){int at=Record(p[node.Item2],node.Item2,2048,true,[0]);at+=Record(p[node.Item2].AsSpan(at),28,2048,true,[1]);if(node.Item2==28){at+=Record(p[28].AsSpan(at),31,2048,true,"WHITE_01"u8.ToArray());Record(p[28].AsSpan(at),33,2048,true,"WHITE_02"u8.ToArray());}else Record(p[node.Item2].AsSpan(at),node.Item2==31?50u:51u,node.Item2==31?4u:5u,false,"A.BIN;1"u8.ToArray());}
        foreach(var node in supp){int at=Record(p[node.Item2],node.Item2,2048,true,[0]);at+=Record(p[node.Item2].AsSpan(at),29,2048,true,[1]);if(node.Item2==29){uint black=supp.Single(x=>x.Item1=="white_black").Item2,maroon=supp.Single(x=>x.Item1=="white_maroon").Item2;at+=Record(p[29].AsSpan(at),black,2048,true,Encoding.BigEndianUnicode.GetBytes("white_black"));Record(p[29].AsSpan(at),maroon,2048,true,Encoding.BigEndianUnicode.GetBytes("white_maroon"));}else{bool maroon=node.Item1=="white_maroon";Record(p[node.Item2].AsSpan(at),maroon?50u:51u,maroon?4u:5u,false,Encoding.BigEndianUnicode.GetBytes("A.bin;1"));}}
        Array.Fill(p[50],(byte)50,0,4);Array.Fill(p[51],(byte)51,0,5);return p;
    }
    private static int Table(byte[] page,(string,uint,ushort)[] nodes,bool big,bool unicode){int at=0;foreach(var node in nodes){byte[] name=node.Item1==""?[0]:(unicode?Encoding.BigEndianUnicode:Encoding.ASCII).GetBytes(node.Item1);page[at]=(byte)name.Length;if(big){BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(at+2),node.Item2);BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(at+6),node.Item3);}else{BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(at+2),node.Item2);BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(at+6),node.Item3);}name.CopyTo(page,at+8);at+=8+name.Length+(name.Length&1);}return at;}
    internal static int Record(Span<byte> p,uint lba,uint bytes,bool directory,byte[] name){int n=33+name.Length+(name.Length%2==0?1:0);p=p[..n];p.Clear();p[0]=(byte)n;Both(p[2..],lba);Both(p[10..],bytes);p[18]=98;p[19]=p[20]=1;p[25]=(byte)(directory?2:0);p[28]=p[31]=1;p[32]=(byte)name.Length;name.CopyTo(p[33..]);return n;}
    private static void Both(Span<byte> p,uint value){BinaryPrimitives.WriteUInt32LittleEndian(p,value);BinaryPrimitives.WriteUInt32BigEndian(p[4..],value);}
    internal static byte[] Raw(byte[][] p,int mode){var b=new byte[p.Length*2352];for(int n=0;n<p.Length;n++)if(mode==1)SkeletonResurrectionService.BuildMode1Sector(n,p[n],b.AsSpan(n*2352,2352));else SkeletonResurrectionService.BuildMode2Form1Sector(n,p[n],0,0,8,0,b.AsSpan(n*2352,2352));return b;}
    internal static void Dump(StringBuilder s,int lba,byte[] p){s.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel ==========");for(int n=0;n<p.Length;n+=16)s.AppendLine($"{n:X4} : "+string.Join(' ',p.Skip(n).Take(16).Select(b=>b.ToString("X2"))));}
    private sealed class Immediate(List<string> lines):IProgress<string>{public void Report(string text)=>lines.Add(text);}
}
