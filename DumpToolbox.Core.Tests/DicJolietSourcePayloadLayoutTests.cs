using System.Text;
using System.Buffers.Binary;
using DumpToolbox.Core.Mastering;
using static DumpToolbox.Core.Tests.DicJolietPathTableTerminatorRecoveryTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietSourcePayloadLayoutTests
{
    [Theory]
    [InlineData(1,"direct")][InlineData(2,"direct")][InlineData(1,"shared")][InlineData(2,"shared")]
    [InlineData(1,"md5")][InlineData(2,"sha1")][InlineData(1,"nohash")][InlineData(2,"missing")]
    [InlineData(1,"capture")][InlineData(2,"root-evidence")][InlineData(1,"image-source")]
    [InlineData(2,"generated")][InlineData(1,"source-length")][InlineData(2,"updated")]
    [InlineData(1,"profile")][InlineData(2,"base")]
    public async Task SeparateRootAndSourcePayloadAnchorsRequireNativeEvidenceAndEveryHash(int mode,string fault)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string files=Path.Combine(root,"files"),image=Path.Combine(root,"base.bin"),target=Path.Combine(root,"target.bin"),log=Path.Combine(root,"disc_volDesc.txt"),main=Path.Combine(root,"disc_mainInfo.txt");Directory.CreateDirectory(files);
            var pages=Enumerable.Range(0,256).Select(_=>new byte[2048]).ToArray();Descriptor(pages[16],1,24,2048,20,22,10);Descriptor(pages[17],2,254,2048,26,28,48);
            foreach(int vd in new[]{16,17}){BinaryPrimitives.WriteUInt32LittleEndian(pages[vd].AsSpan(80),256);BinaryPrimitives.WriteUInt32BigEndian(pages[vd].AsSpan(84),256);Array.Clear(pages[vd],574,128);(vd==16?Encoding.ASCII:Encoding.BigEndianUnicode).GetBytes(fault=="profile"?"UNKNOWN":"GEAR").CopyTo(pages[vd],574);}
            pages[18][0]=255;"CD001"u8.CopyTo(pages[18].AsSpan(1));pages[18][6]=1;Table(pages[20],24,1,[0],false);Table(pages[22],24,1,[0],true);
            var entries=new List<SkeletonContentEntry>();var matches=new Dictionary<string,SkeletonSourceMatch>();
            foreach(var item in new[]{("A_A.BIN","a/a.bin",40u),("A_B.BIN","a/b.bin",41u),("A_C.BIN","a/child/c.bin",50u),("Z_Z.BIN","Z/z.bin",60u),("ROOT.BIN","root.bin",70u)})
            {
                byte[] data=[(byte)item.Item3,1,2,3];string source=Path.Combine(files,item.Item2.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(source)!);File.WriteAllBytes(source,data);data.CopyTo(pages[item.Item3],0);
                var e=new SkeletonContentEntry("/"+item.Item1,item.Item3,4,null,null,RequiresSource:true,RecordingTime:new(2010,1,1,0,0,0,TimeSpan.Zero));entries.Add(e);matches[e.Path]=new(e,source,"",false,"Joliet collision alias -> DIC primary ISO9660 record + exact unique size",item.Item2);
            }
            int p=Record(pages[24],24,2048,2,[0]);p+=Record(pages[24].AsSpan(p),24,2048,2,[1]);foreach(var e in entries)p+=Record(pages[24].AsSpan(p),(uint)e.ExtentLba,4,0,Encoding.ASCII.GetBytes(e.Path[1..]));
            var wanted=pages.Select(b=>b.ToArray()).ToArray();
            void WriteDirectory(int at,int parent,(string Name,uint Extent,bool Dir)[] contents)
            {
                int n=Record(wanted[at],(uint)at,2048,2,[0]);n+=Record(wanted[at].AsSpan(n),(uint)parent,2048,2,[1]);
                foreach(var e in contents.OrderBy(e=>e.Name,StringComparer.OrdinalIgnoreCase))n+=Record(wanted[at].AsSpan(n),e.Extent,e.Dir?2048u:4u,e.Dir?(byte)2:(byte)0,Encoding.BigEndianUnicode.GetBytes(e.Name));
            }
            WriteDirectory(254,254,[("a",38,true),("Z",58,true),("root.bin",70,false)]);WriteDirectory(38,254,[("a.bin",40,false),("b.bin",41,false),("child",48,true)]);WriteDirectory(48,38,[("c.bin",50,false)]);WriteDirectory(58,254,[("z.bin",60,false)]);
            foreach(int at in new[]{26,28}){bool be=at==28;int n=Table(wanted[at],254,1,[0],be);n+=Table(wanted[at].AsSpan(n),58,1,Encoding.BigEndianUnicode.GetBytes("Z"),be);n+=Table(wanted[at].AsSpan(n),38,1,Encoding.BigEndianUnicode.GetBytes("a"),be);Table(wanted[at].AsSpan(n),48,3,Encoding.BigEndianUnicode.GetBytes("child"),be);}
            byte[] before=DicJolietPrimaryExtentTests.Raw(pages,mode),expected=DicJolietPrimaryExtentTests.Raw(wanted,mode);File.WriteAllBytes(image,before);File.WriteAllBytes(target,expected);
            File.WriteAllText(log,"========== LBA[000016, test]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 256\nApplication Identifier: "+(fault=="profile"?"UNKNOWN":"GEAR")+"\nVolume Creation Date and Time: 2010-01-01 00:00:00\n");
            var text=new StringBuilder("========== Check Volume Descriptor ==========\n");foreach(int at in new[]{16,20,22,24})DicJolietPrimaryExtentTests.Dump(text,at,pages[at]);if(fault!="root-evidence")DicJolietPrimaryExtentTests.Dump(text,17,pages[17]);if(fault=="capture")DicJolietPrimaryExtentTests.Dump(text,38,pages[38]);File.WriteAllText(main,text.ToString());
            var hasher=new HashCalculationService();var h=await hasher.CalculateAsync(target,new());var i=new SkeletonInspectionResult(image,log,SkeletonImageKind.Raw2352,2352,0,256,entries,"",entries.Count,0,SkeletonSourceKind.DiscImageCreator,h.Hashes["CRC32"],h.Hashes["MD5"],h.Hashes["SHA-1"],CompanionPaths:[main]);
            if(fault=="md5")i=i with{ExpectedImageMd5=new string('0',32)};if(fault=="sha1")i=i with{ExpectedImageSha1=new string('0',40)};if(fault=="nohash")i=i with{ExpectedImageMd5=null,ExpectedImageSha1=null};if(fault=="base")i=i with{BaseLba=1};
            if(fault=="missing")matches.Remove(entries[0].Path);if(fault=="image-source")matches[entries[0].Path]=matches[entries[0].Path] with{SourceImageLba=40};if(fault=="generated")matches[entries[0].Path]=matches[entries[0].Path] with{GeneratedPayload=[40,1,2,3]};if(fault=="source-length")File.AppendAllText(matches[entries[0].Path].SourcePath,"x");
            var current=new DicJolietNameUpdateResult(fault=="updated",0,0,0,"contiguous tree unavailable",[]);var baseline=await hasher.CalculateAsync(image,new());bool good=fault is "direct" or "shared";
            if(fault=="shared")Assert.True(await new DicRebuildRecoveryService().TryRecoverAsync(i,new(image,matches.Count,0,before.Length),matches,files,current,false,baseline));
            else { var result=await new DicJolietSourcePayloadLayoutRecoveryService().TryRecoverAsync(i,image,matches,files,current,baseline); if(good && result is null){ var q=await new DicLogImportService().PreviewMatchedJolietVariationAsync(i,matches,files,false,new(JolietRecordOrdering.CaseInsensitiveUcs2Identifier,JolietPathTableOrdering.PreservePrimaryDirectoryOrder,false,JolietNameShortening.Preserve,false,DirectoryAllocation:JolietDirectoryAllocation.SourcePayloadMinimumTwo)); Assert.True(q.Update.Updated,q.Update.ToString()+" | "+string.Join(";",q.Update.Warnings));string candidate=Path.Combine(root,"preview.bin");await new DicLogImportService().MaterializeJolietPreviewAsync(image,candidate,q);var c=File.ReadAllBytes(candidate);var differences=Enumerable.Range(0,c.Length).Where(n=>c[n]!=expected[n]).Take(40).Select(n=>$"{n/2352}:{n%2352} {c[n]:X2}/{expected[n]:X2}");Assert.Fail(q.Update.ToString()+" | "+string.Join(";",q.Update.Warnings)+" | "+string.Join(",",differences)); } Assert.Equal(good,result is not null); }
            Assert.Equal(good?expected:before,File.ReadAllBytes(image));Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));
        }
        finally{Directory.Delete(root,true);}
    }
}






