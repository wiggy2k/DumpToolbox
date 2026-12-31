using System.Buffers.Binary;
using System.Text;
using static DumpToolbox.Core.Tests.DicJolietPrimaryExtentTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietTablePrefixTests
{
    [Theory]
    [InlineData(1,"valid")][InlineData(2,"valid")]
    [InlineData(1,"overlay")][InlineData(2,"overlay")]
    [InlineData(1,"captured")][InlineData(2,"captured")]
    [InlineData(1,"live-file")][InlineData(2,"live-file")]
    [InlineData(1,"raw-fault")][InlineData(2,"raw-fault")]
    [InlineData(1,"occupied")][InlineData(2,"occupied")]
    [InlineData(1,"one-page")][InlineData(2,"no-marker")]
    [InlineData(1,"wrong-spacing")][InlineData(2,"wrong-root")]
    public void OnlyUncapturedPaddingCanRepeatTheGeneratedSupplementaryPrefix(int mode,string fault)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var p=Pages(false,fault!="no-marker");var pl=p[20].ToArray();var pm=p[22].ToArray();var sl=p[24].ToArray();var sm=p[26].ToArray();
            p[20]=pm;p[24]=pl;p[22]=sm;p[26]=sl;
            void Both(byte[] b,int at,uint value){BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at),value);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at+4),value);}
            Both(p[16],132,1000);Both(p[17],132,fault=="one-page"?1000u:2050u);
            BinaryPrimitives.WriteUInt32LittleEndian(p[16].AsSpan(140),24);BinaryPrimitives.WriteUInt32BigEndian(p[16].AsSpan(148),20);
            BinaryPrimitives.WriteUInt32LittleEndian(p[17].AsSpan(140),fault=="wrong-spacing"?27u:26u);BinaryPrimitives.WriteUInt32BigEndian(p[17].AsSpan(148),22);
            if(fault=="wrong-root")Both(p[17],158,30);
            if(fault=="occupied")p[21][100]=55;
            string image=Path.Combine(root,"image.bin"),main=Path.Combine(root,"disc_mainInfo.txt");var bytes=Raw(p,mode);File.WriteAllBytes(image,bytes);
            var text=new StringBuilder();foreach(int l in new[]{16,17,20,24,28,31,33})Dump(text,l,p[l]);if(fault=="captured")Dump(text,21,p[21]);File.WriteAllText(main,text.ToString());
            var entries=fault=="live-file"?new[]{new SkeletonContentEntry("/OWN.DAT",21,1,null,null,RequiresSource:true)}:Array.Empty<SkeletonContentEntry>();
            var i=new SkeletonInspectionResult(image,Path.Combine(root,"disc_volDesc.txt"),SkeletonImageKind.Raw2352,2352,0,96,entries,"",0,0,SkeletonSourceKind.DiscImageCreator,CompanionPaths:[main]);
            if(fault=="raw-fault")i=i with{DicUnresolvedEccEdcMismatchLbas=new HashSet<long>{21}};
            var metadata=new List<ImageBytePatch>();
            if(fault=="overlay")
            {
                var changed=Pages(false);changed[22]=p[22].ToArray();changed[22][1000]=99;byte[] raw=Raw(changed,mode);
                metadata.Add(new(22*2352,bytes.AsSpan(22*2352,2352).ToArray(),raw.AsSpan(22*2352,2352).ToArray()));
            }
            var patches=DicJolietTablePrefixRecoveryService.AppendPrefixes(i,image,metadata);
            bool valid=fault is "valid" or "overlay";Assert.Equal(valid,patches is not null);
            if(patches is not null)
            {
                Assert.Equal(2+metadata.Count,patches.Count);int u=mode==1?16:24;
                foreach(var pair in new[]{(Gap:21,Source:22),(Gap:25,Source:26)})
                {
                    var copied=patches.Single(p=>p.Offset==pair.Gap*2352).Replacement;var source=metadata.FirstOrDefault(p=>p.Offset==pair.Source*2352)?.Replacement??bytes.AsSpan(pair.Source*2352,2352).ToArray();
                    Assert.Equal(source.AsSpan(u,2048).ToArray(),copied.AsSpan(u,2048).ToArray());Assert.Equal(bytes.AsSpan(pair.Gap*2352,u).ToArray(),copied.AsSpan(0,u).ToArray());
                    var canonical=copied.ToArray();SkeletonResurrectionService.RebuildForm1ProtectionFields(canonical);Assert.Equal(canonical,copied);
                }
            }
            Assert.Equal(bytes,File.ReadAllBytes(image));
        }
        finally{Directory.Delete(root,true);}
    }
}
