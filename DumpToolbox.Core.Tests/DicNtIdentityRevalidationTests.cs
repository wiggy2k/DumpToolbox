using System.Reflection;

namespace DumpToolbox.Core.Tests;

public sealed class DicNtIdentityRevalidationTests
{
    [Theory]
    [InlineData("exact")][InlineData("wrong-alias")][InlineData("wrong-time")]
    [InlineData("wrong-parent")][InlineData("ambiguous")][InlineData("different-assignment")]
    [InlineData("image-source")][InlineData("generated")][InlineData("padding")]
    [InlineData("shared-claim")][InlineData("non-dic")][InlineData("cancel")]
    public void AlreadyMatchedIdentityIsRevalidatedWithoutChangingSourceAssignment(string fault)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(Path.Combine(root,"Data"));
        try
        {
            string path=Path.Combine(root,"Data","Extended documentation.txt");File.WriteAllBytes(path,[1,2,3,4]);
            var stamp=new DateTime(2001,2,3,4,5,6,DateTimeKind.Utc);File.SetLastWriteTimeUtc(path,stamp);
            var alias=(Func<string,string>)typeof(SkeletonResurrectionService).GetMethod("WindowsHashed83Leaf",BindingFlags.Static|BindingFlags.NonPublic)!.CreateDelegate(typeof(Func<string,string>));
            string leaf=alias(Path.GetFileName(path));string primary="/DATA/"+(fault=="wrong-alias"?"AA0000~1.TXT":leaf);
            var e=new SkeletonContentEntry(primary,80,4,null,null,RecordingTime:new(stamp),IsoOriginalPath:primary);
            if(fault=="wrong-time")e=e with{RecordingTime=new(stamp.AddDays(2))};
            var m=new SkeletonSourceMatch(e,path,"",false,"Same-directory exact size + unique DIC recording timestamp","Data/Extended documentation.txt");
            if(fault=="image-source")m=m with{SourceImageLba=80};
            if(fault=="generated")m=m with{GeneratedPayload=[1,2,3,4]};
            if(fault=="padding")m=m with{SourceZeroPaddingBytes=1};
            var files=new List<FileInfo>{new(path)};var relative=new Dictionary<string,string>{{path,fault=="wrong-parent"?"Other/Extended documentation.txt":"Data/Extended documentation.txt"}};
            if(fault is "ambiguous" or "different-assignment")
            {
                string second=Path.Combine(root,"second.txt");File.WriteAllBytes(second,[1,2,3,4]);File.SetLastWriteTimeUtc(second,stamp);files.Add(new(second));relative[second]=relative[path];
                if(fault=="different-assignment"){files.RemoveAt(0);relative.Remove(path);}
            }
            var matches=new Dictionary<string,SkeletonSourceMatch>{{e.Path,m}};
            if(fault=="shared-claim"){var other=e with{Path="/OTHER",ExtentLba=81};matches[other.Path]=m with{Entry=other};}
            var i=new SkeletonInspectionResult("","",SkeletonImageKind.Raw2352,2352,0,200,[e],"",1,0,
                fault=="non-dic"?SkeletonSourceKind.Redumper:SkeletonSourceKind.DiscImageCreator);
            using var stop=new CancellationTokenSource();if(fault=="cancel")stop.Cancel();
            if(fault=="cancel")Assert.ThrowsAny<OperationCanceledException>(()=>SkeletonResurrectionService.RevalidateWindowsHashedDicIdentities(i,matches,files.ToArray(),relative,root,stop.Token));
            else SkeletonResurrectionService.RevalidateWindowsHashedDicIdentities(i,matches,files.ToArray(),relative,root,default);
            Assert.Equal(path,matches[e.Path].SourcePath);
            Assert.Equal(fault=="exact",matches[e.Path].MatchMethod=="DICSimulator WINDOWS_NT_HASHED_83_EXACT");
        }
        finally{Directory.Delete(root,true);}
    }
}
