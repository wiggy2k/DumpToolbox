using System.Text;
using DumpToolbox.Core.Mastering;
using static DumpToolbox.Core.Tests.DicJolietPathTableTerminatorRecoveryTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietExactNativeTableTests
{
    [Theory]
    [InlineData(1,"direct")][InlineData(2,"direct")][InlineData(1,"shared")][InlineData(2,"shared")]
    [InlineData(1,"md5")][InlineData(2,"sha1")][InlineData(1,"nohash")][InlineData(2,"missing")]
    [InlineData(1,"capture")][InlineData(2,"no-table-log")][InlineData(1,"image-source")]
    [InlineData(2,"generated")][InlineData(1,"source-length")][InlineData(2,"base")][InlineData(1,"size")]
    public async Task ExactBoundaryAndLoggedTableNumberingComposeWithoutChangingRecordOrder(int mode,string fault)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string sources=Path.Combine(root,"files"),image=Path.Combine(root,"base.bin"),target=Path.Combine(root,"target.bin"),log=Path.Combine(root,"disc_volDesc.txt"),main=Path.Combine(root,"disc_mainInfo.txt");
            Directory.CreateDirectory(sources);var pages=Enumerable.Range(0,128).Select(_=>new byte[2048]).ToArray();
            Descriptor(pages[16],1,28,2048,20,22,30);Descriptor(pages[17],2,29,4096,24,26,30);
            Encoding.ASCII.GetBytes("ORDINARY").CopyTo(pages[16],8);Encoding.BigEndianUnicode.GetBytes("ORDINARY").CopyTo(pages[17],8);
            pages[18][0]=255;"CD001"u8.CopyTo(pages[18].AsSpan(1));pages[18][6]=1;
            var entries=new List<SkeletonContentEntry>();var matches=new Dictionary<string,SkeletonSourceMatch>();uint lba=40;
            foreach(string relative in Enumerable.Range(0,34).Select(n=>$"F{n:000}.BIN").Concat([new string('Y',13)+".BIN","z-last.bin","a/anchor.bin","Z/anchor.bin"]))
            {
                string path=Path.Combine(sources,relative.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(path)!);byte[] data=[(byte)lba,2,3,4];File.WriteAllBytes(path,data);data.CopyTo(pages[lba],0);
                var e=new SkeletonContentEntry("/"+relative.ToUpperInvariant(),lba++,4,null,null,RequiresSource:true,RecordingTime:new(2010,1,1,0,0,0,TimeSpan.Zero));entries.Add(e);matches[e.Path]=new(e,path,"",false,"Joliet path -> DIC primary ISO9660 record + exact size",relative);
            }
            foreach(int at in new[]{28,31,33})
            {
                int p=Record(pages[at],(uint)at,2048,2,[0]);p+=Record(pages[at].AsSpan(p),28,2048,2,[1]);
                if(at==28)
                {
                    p+=Record(pages[at].AsSpan(p),31,2048,2,"A"u8.ToArray());p+=Record(pages[at].AsSpan(p),33,2048,2,"Z"u8.ToArray());
                    foreach(var e in entries.Take(36))p+=Record(pages[at].AsSpan(p),(uint)e.ExtentLba,4,0,Encoding.ASCII.GetBytes(e.Path[1..]));
                }
                else{var e=entries[at==31?^2:^1];Record(pages[at].AsSpan(p),(uint)e.ExtentLba,4,0,"ANCHOR.BIN"u8.ToArray());}
            }
            foreach(int at in new[]{20,22}){int p=Table(pages[at],28,1,[0],at==22);p+=Table(pages[at].AsSpan(p),31,1,"A"u8.ToArray(),at==22);Table(pages[at].AsSpan(p),33,1,"Z"u8.ToArray(),at==22);}
            void Supplementary(byte[][] data,bool reserve,bool nativeTables)
            {
                var rows=new List<byte[]>();byte[] Row(uint extent,uint length,bool directory,byte[] name){var b=new byte[255];int n=Record(b,extent,length,directory?(byte)2:(byte)0,name);return b[..n];}
                rows.Add(Row(29,4096,true,[0]));rows.Add(Row(29,4096,true,[1]));rows.Add(Row(34,2048,true,Encoding.BigEndianUnicode.GetBytes("Z")));rows.Add(Row(32,2048,true,Encoding.BigEndianUnicode.GetBytes("a")));
                foreach(var e in entries.Take(36)){string name=matches[e.Path].SourceRelativePath!+";1";rows.Add(Row((uint)e.ExtentLba,4,false,Encoding.BigEndianUnicode.GetBytes(name)));}
                rows=rows.Take(2).Concat(rows.Skip(2).OrderBy(r=>Encoding.BigEndianUnicode.GetString(r,33,r[32]),StringComparer.Ordinal)).ToList();
                int position=0;foreach(var row in rows){int offset=position%2048;if(offset+row.Length>2048||reserve&&offset+row.Length==2048)position+=2048-offset;row.CopyTo(data[29+position/2048],position%2048);position+=row.Length;}
                foreach(int at in new[]{32,34}){int p=Record(data[at],(uint)at,2048,2,[0]);p+=Record(data[at].AsSpan(p),29,4096,2,[1]);var e=entries[at==32?^2:^1];Record(data[at].AsSpan(p),(uint)e.ExtentLba,4,0,Encoding.BigEndianUnicode.GetBytes("anchor.bin;1"));}
                foreach(int at in new[]{24,26}){bool be=at==26;int p=Table(data[at],29,1,[0],be);foreach(var node in nativeTables?new[]{("a",32u),("Z",34u)}:new[]{("Z",34u),("a",32u)})p+=Table(data[at].AsSpan(p),node.Item2,1,Encoding.BigEndianUnicode.GetBytes(node.Item1),be);}
            }
            var expected=pages.Select(p=>p.ToArray()).ToArray();Supplementary(pages,false,false);Supplementary(expected,true,true);
            byte[] before=DicJolietPrimaryExtentTests.Raw(pages,mode),wanted=DicJolietPrimaryExtentTests.Raw(expected,mode);File.WriteAllBytes(image,before);File.WriteAllBytes(target,wanted);
            var text=new StringBuilder("========== Check Volume Descriptor ==========\n");foreach(int at in new[]{16,17,20,22,28,31,33})DicJolietPrimaryExtentTests.Dump(text,at,pages[at]);
            if(fault=="capture")DicJolietPrimaryExtentTests.Dump(text,24,pages[24]);File.WriteAllText(main,text.ToString());
            var description=new StringBuilder("========== LBA[000016, test]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 128\nPath Table Size: 30\nLocation of Occurrence of Path Table: 20\n");
            if(fault!="no-table-log")
            {
                description.AppendLine("========== LBA[000020, test]: Path Table Record ==========");foreach(var node in new[]{("\0",28),("A",31),("Z",33)})description.AppendLine($"Length of Directory Identifier: 1\nLength of Extended Attribute Record: 0\nPosition of Extent: {node.Item2}\nNumber of Upper Directory: 1\nDirectory Identifier: {node.Item1}\n");
            }
            File.WriteAllText(log,description.ToString());var hash=new HashCalculationService();var h=await hash.CalculateAsync(target,new());
            var i=new SkeletonInspectionResult(image,log,SkeletonImageKind.Raw2352,2352,0,128,entries,"",entries.Count,0,SkeletonSourceKind.DiscImageCreator,h.Hashes["CRC32"],h.Hashes["MD5"],h.Hashes["SHA-1"],CompanionPaths:[main]);
            if(fault=="md5")i=i with{ExpectedImageMd5=new string('0',32)};if(fault=="sha1")i=i with{ExpectedImageSha1=new string('0',40)};if(fault=="nohash")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};
            if(fault=="missing")matches.Remove(entries[0].Path);if(fault=="image-source")matches[entries[0].Path]=matches[entries[0].Path] with{SourceImageLba=40};if(fault=="generated")matches[entries[0].Path]=matches[entries[0].Path] with{GeneratedPayload=[40,2,3,4]};
            if(fault=="source-length")File.AppendAllText(matches[entries[0].Path].SourcePath,"x");if(fault=="base")i=i with{BaseLba=1};if(fault=="size")i=i with{SectorCount=127};
            var current=new DicJolietNameUpdateResult(true,entries.Count,0,entries.Count,"ordinary",[]){RecordOrdering=JolietRecordOrdering.CaseSensitiveUcs2Identifier,PathTableOrdering=JolietPathTableOrdering.CaseSensitiveUcs2Identifier};var baseline=await hash.CalculateAsync(image,new());bool good=fault is "direct" or "shared";
            if(fault=="direct"&&mode==1)
            {
                var preview=await new DicLogImportService().PreviewMatchedJolietVariationAsync(i,matches,sources,false,
                    new(JolietRecordOrdering.CaseSensitiveUcs2Identifier,JolietPathTableOrdering.PreservePrimaryDirectoryOrder,true,JolietNameShortening.Preserve,false,ReserveDirectorySectorTerminator:true));
                var check=before.ToArray();foreach(var p in preview.Patches)p.Replacement.CopyTo(check,(int)p.Offset);
                var differences=Enumerable.Range(0,check.Length).Where(n=>check[n]!=wanted[n]).GroupBy(n=>n/2352).Select(g=>$"{g.Key}: {string.Join(',',g.Take(8).Select(n=>n%2352))}");
                Assert.True(check.SequenceEqual(wanted),string.Join(" | ",differences)+" WARNINGS: "+string.Join(" | ",preview.Update.Warnings));
            }
            if(fault=="shared")Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i,new(image,matches.Count,0,before.Length),matches,sources,current,false,baseline));
            else Assert.Equal(good,await new DicJolietExactFitRecoveryService().TryRecoverAsync(i,image,matches,sources,current,baseline) is not null);
            Assert.Equal(good?wanted:before,File.ReadAllBytes(image));Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));
        }
        finally{Directory.Delete(root,true);}
    }
}
