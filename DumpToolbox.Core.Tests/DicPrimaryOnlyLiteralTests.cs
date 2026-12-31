namespace DumpToolbox.Core.Tests;

public sealed class DicPrimaryOnlyLiteralTests
{
    [Theory]
    [InlineData("complete", true)]
    [InlineData("joliet", false)]
    [InlineData("other supplementary", false)]
    [InlineData("truncated", false)]
    [InlineData("broken signature", false)]
    [InlineData("invalid version", false)]
    public async Task CompletePrimaryNamespacePermitsReciprocalLiteralLongNames(string obstacle, bool expected)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string files=Path.Combine(root,"files");Directory.CreateDirectory(Path.Combine(files,"SHADERS"));
            string[] names=["ps_luminance_CtcAtc_CxAtx.pso","ps_luminance_CtcAtc_CxAt~x.pso"];
            for(int n=0;n<2;n++)File.WriteAllBytes(Path.Combine(files,"SHADERS",names[n]),Enumerable.Repeat((byte)(n+1),528).ToArray());
            byte[] image=new byte[40*2048];
            void Descriptor(int lba,byte type){int p=lba*2048;image[p]=type;"CD001"u8.CopyTo(image.AsSpan(p+1));image[p+6]=1;}
            Descriptor(16,1);
            if(obstacle is "joliet" or "other supplementary") {Descriptor(17,2);if(obstacle=="joliet")"%/@"u8.CopyTo(image.AsSpan(17*2048+88));Descriptor(18,255);}
            else if(obstacle!="truncated")Descriptor(17,255);
            if(obstacle=="broken signature")image[17*2048+1]=0;
            if(obstacle=="invalid version")image[16*2048+6]=0;
            string path=Path.Combine(root,"native.iso");File.WriteAllBytes(path,image);
            var entries=names.Select((name,n)=>new SkeletonContentEntry("/SHADERS/"+name,30u+(uint)n,528,null,null,RequiresSource:true)).ToArray();
            var inspection=new SkeletonInspectionResult(path,"",SkeletonImageKind.Cooked2048,2048,0,40,entries,"",2,0,SkeletonSourceKind.DiscImageCreator);
            Assert.Equal(expected,SkeletonResurrectionService.HasCompletePrimaryOnlyNamespace(inspection));
            var matches=await new SkeletonResurrectionService().MatchSourcesAsync(inspection,files,true);
            Assert.Equal(expected,matches.ContainsKey(entries[1].Path));
            if(expected)Assert.All(entries,e=>Assert.Equal(e.Path.TrimStart('/'),matches[e.Path].SourceRelativePath));
        }
        finally {Directory.Delete(root,true);}
    }
}
