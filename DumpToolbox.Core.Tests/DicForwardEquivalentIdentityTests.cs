namespace DumpToolbox.Core.Tests;

public sealed class DicForwardEquivalentIdentityTests
{
    [Theory]
    [InlineData(0, null, 2)]
    [InlineData(19, null, 2)]
    [InlineData(0, "wrong bytes", 0)]
    [InlineData(0, "fixed owner", 0)]
    [InlineData(0, "missing payload", 0)]
    [InlineData(0, "source kind", 0)]
    [InlineData(0, "image source", 0)]
    [InlineData(0, "size", 0)]
    public void DegreeOnePayloadAnchorsDoNotMultiplyForwardAssignments(int anchors, string? obstacle, int expected)
    {
        using var f = new Files(); string dir=Path.Combine(f.Root,"Long folder"); Directory.CreateDirectory(dir);
        string a=Path.Combine(dir,"Daily report.dat"),b=Path.Combine(dir,"Daily repeat.dat");File.WriteAllBytes(a,[1]);File.WriteAllBytes(b,[1]);
        var first=new SkeletonContentEntry("/LONGFO~1/DAILYREP.DAT",50,1,null,null,RequiresSource:true);
        var second=first with {Path="/LONGFO~1/DAILY~2.DAT",ExtentLba=51};
        var matches=new Dictionary<string,SkeletonSourceMatch> { [first.Path]=Match(first,a),[second.Path]=Match(second,a) };
        for(int n=0;n<anchors;n++)
        {
            string path=Path.Combine(f.Root,$"Fixed {n:00}.dat");File.WriteAllBytes(path,[(byte)(10+n)]);
            var entry=first with {Path=$"/FIXED{n:00}.DAT",ExtentLba=(uint)(60+n)};matches[entry.Path]=Match(entry,path);
        }
        if(obstacle=="wrong bytes")File.WriteAllBytes(b,[2]);
        if(obstacle=="size")File.WriteAllBytes(a,[1,2]);
        if(obstacle=="image source")matches[first.Path]=matches[first.Path] with {SourceImageLba=0};
        if(obstacle=="fixed owner")
        {
            var owner=first with {Path="/LONGFO~1/OWNER.DAT",ExtentLba=90};
            matches[owner.Path]=new(owner,b,"",false,"exact","Long folder/Daily repeat.dat");
        }
        var entries=matches.Values.Select(m=>m.Entry).ToArray();
        if(obstacle=="missing payload")entries=entries.Append(first with {Path="/ABSENT.DAT"}).ToArray();
        var i=Inspect(entries);if(obstacle=="source kind")i=i with {SourceKind=SkeletonSourceKind.Redumper};
        var plans=DicEquivalentSourceIdentityRecoveryService.BuildForwardProjectionPlans(i,matches,f.Root,default);
        Assert.Equal(expected,plans.Count);
        Assert.All(plans,p=>Assert.Equal(p.Count,p.Values.Select(m=>m.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count()));
        Assert.Null(matches[first.Path].SourceRelativePath);
    }

    [Theory]
    [InlineData(5,32)]
    [InlineData(6,0)]
    public void ForwardAssignmentsKeepCompletePlanBudget(int groups,int expected)
    {
        using var f=new Files();var matches=new Dictionary<string,SkeletonSourceMatch>();
        for(int n=0;n<groups;n++)
        {
            string a=Path.Combine(f.Root,$"fam{n:00} alpha.dat"),b=Path.Combine(f.Root,$"fam{n:00} beta.dat");File.WriteAllBytes(a,[1]);File.WriteAllBytes(b,[1]);
            var entry=new SkeletonContentEntry($"/FAM{n:00}~1.DAT",(uint)(40+n),1,null,null,RequiresSource:true);matches[entry.Path]=Match(entry,a);
        }
        Assert.Equal(expected,DicEquivalentSourceIdentityRecoveryService.BuildForwardProjectionPlans(Inspect(matches.Values.Select(m=>m.Entry).ToArray()),matches,f.Root,default).Count);
    }

    [Fact]
    public void NativeAndVisibleParentsRemainConsistentAndInjective()
    {
        using var f=new Files();var matches=new Dictionary<string,SkeletonSourceMatch>();
        foreach(string parent in new[]{"Saved Races","Saved Replays"})
        {
            string path=Path.Combine(f.Root,parent);Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(path,"one.txt"),[1]);File.WriteAllBytes(Path.Combine(path,"two.txt"),[2]);
        }
        for(int n=1;n<=2;n++)foreach(string name in new[]{"ONE.TXT","TWO.TXT"})
        {
            var entry=new SkeletonContentEntry($"/SAVEDR~{n}/{name}",(uint)(40+matches.Count),1,null,null,RequiresSource:true);
            matches[entry.Path]=Match(entry,Path.Combine(f.Root,"Saved Races",name.ToLowerInvariant()));
        }
        var plans=DicEquivalentSourceIdentityRecoveryService.BuildForwardProjectionPlans(Inspect(matches.Values.Select(m=>m.Entry).ToArray()),matches,f.Root,default);
        Assert.Equal(2,plans.Count);
        Assert.All(plans,p=>Assert.All(p.GroupBy(v=>v.Key.Split('/')[1]),g=>
            Assert.Single(g.Select(v=>Path.GetDirectoryName(v.Value.SourcePath)).Distinct(StringComparer.OrdinalIgnoreCase))));
    }

    static SkeletonSourceMatch Match(SkeletonContentEntry entry,string path)=>new(entry,path,"",false,SkeletonResurrectionService.EquivalentDicPayloadMatchMethod);
    static SkeletonInspectionResult Inspect(SkeletonContentEntry[] entries)=>new("unused","",SkeletonImageKind.Cooked2048,2048,0,200,entries,"",0,0,SkeletonSourceKind.DiscImageCreator);
    sealed class Files:IDisposable {public string Root {get;}=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));public Files()=>Directory.CreateDirectory(Root);public void Dispose()=>Directory.Delete(Root,true);}
}
