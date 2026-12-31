namespace DumpToolbox.Core.Tests;

public sealed class DicEmptySubtreeSourcesTests
{
    [Fact]
    public void SoleResidualEmptyChildDoesNotNeedAReversibleAlias()
    {
        var map=DicLogImportService.MapCompleteEmptyDirectoryNames(["OPAQUE~1.PL"],["Readable.dotted.directory.pl"]);
        Assert.Equal("Readable.dotted.directory.pl",Assert.Single(map).Value);
        Assert.Empty(DicLogImportService.MapCompleteEmptyDirectoryNames(["OPAQUE~1.PL"],["one","two"]));
        Assert.Empty(DicLogImportService.MapCompleteEmptyDirectoryNames(["ONE","TWO"],["one"]));
    }

    [Theory]
    [InlineData(null,true)]
    [InlineData("missing native",false)]
    [InlineData("missing source",false)]
    [InlineData("source number gap",false)]
    [InlineData("native prefix",false)]
    [InlineData("different source stem",false)]
    [InlineData("duplicate source number",false)]
    public void CompleteEmptyNumericFamilyMapsActualNumbersRatherThanInputOrder(string? obstacle,bool expected)
    {
        string[] native=Enumerable.Range(0,10).Select(n=>"PROFILE"+n).ToArray();
        string[] source=Enumerable.Range(0,10).Select(n=>$"Profile_{n:00}").Reverse().ToArray();
        if(obstacle=="missing native")native=native[..9];
        if(obstacle=="missing source")source=source[..9];
        if(obstacle=="source number gap")source[0]="Profile_20";
        if(obstacle=="native prefix")native[0]="OTHER0";
        if(obstacle=="different source stem")source[0]="Other_09";
        if(obstacle=="duplicate source number")source[0]="Profile_0";
        var map=DicLogImportService.MapCompleteEmptyDirectoryNames(native,source);
        if(expected)for(int n=0;n<10;n++)Assert.Equal($"Profile_{n:00}",map["PROFILE"+n]);
        else Assert.Empty(map);
    }

    [Fact]
    public void DirectoryNumericValuesCanChangePrefixWidthWithoutChangingIdentity()
    {
        var map=DicLogImportService.MapCompleteEmptyDirectoryNames(["PROFIL10","PROFIL11"],["Profile_011","Profile_010"]);
        Assert.Equal("Profile_010",map["PROFIL10"]);Assert.Equal("Profile_011",map["PROFIL11"]);
        Assert.Empty(DicLogImportService.MapCompleteEmptyDirectoryNames(["PROFILE0","PROFILE2"],["Profile_00","Profile_02"]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void PopulatedCollisionSiblingsCannotSupplyAnEmptyDirectoryIdentity(int payloadLength)
    {
        using var f = new SourceTree();
        f.File("group/Long directory documents/French/readme.txt", payloadLength);
        f.File("group/Long directory press releases/German/readme.txt", payloadLength);
        f.Directory("group/Long directory screenshots");
        var paths = DicLogImportService.ReadRetainedEmptyDirectoryPaths(f.Root, default);
        Assert.Equal(["/group/Long directory screenshots"], paths);
        Assert.Equal("Long directory screenshots", DicLogImportService.SelectEmptyDirectorySourceName("LONGDI~4",
            paths.Select(p=>p[(p.LastIndexOf('/')+1)..]).ToArray()));
    }

    [Fact]
    public void NestedEmptyParentsRemainAvailableBesideAPopulatedSibling()
    {
        using var f = new SourceTree();
        f.Directory("retained/Empty parent/Empty child"); f.File("retained/Populated/child/data.bin", 1);
        Assert.Equal(["/retained/Empty parent", "/retained/Empty parent/Empty child"],
            DicLogImportService.ReadRetainedEmptyDirectoryPaths(f.Root, default));
    }

    [Fact]
    public void CompetingEmptyAliasesRemainAmbiguous()
    {
        using var f = new SourceTree(); f.Directory("Long directory samples"); f.Directory("Long directory screenshots");
        var paths = DicLogImportService.ReadRetainedEmptyDirectoryPaths(f.Root, default);
        Assert.Equal(2, paths.Count);
        Assert.Null(DicLogImportService.SelectEmptyDirectorySourceName("LONGDI~4", paths.Select(p=>p.Trim('/')).ToArray()));
    }

    [Fact]
    public void RootFilesDoNotDisqualifyIndependentEmptyFolders()
    {
        using var f = new SourceTree();f.File("readme.txt", 1);f.Directory("Empty");
        Assert.Equal(["/Empty"],DicLogImportService.ReadRetainedEmptyDirectoryPaths(f.Root, default));
    }

    [Fact]
    public void EnumerationPreservesFilesAndDirectoryTimes()
    {
        using var f = new SourceTree();f.Directory("Empty");f.File("Used/data.bin", 3);
        string empty=Path.Combine(f.Root,"Empty"),file=Path.Combine(f.Root,"Used","data.bin");
        var time=new DateTime(2001,2,3,4,5,6,DateTimeKind.Utc);System.IO.Directory.SetLastWriteTimeUtc(empty,time);
        byte[] bytes=System.IO.File.ReadAllBytes(file);DicLogImportService.ReadRetainedEmptyDirectoryPaths(f.Root, default);
        Assert.Equal(time,System.IO.Directory.GetLastWriteTimeUtc(empty));Assert.Equal(bytes,System.IO.File.ReadAllBytes(file));
    }

    [Fact]
    public void CancellationAndMissingTreesDoNotInventNames()
    {
        using var f = new SourceTree();
        Assert.Empty(DicLogImportService.ReadRetainedEmptyDirectoryPaths(Path.Combine(f.Root,"absent"),default));
        using var stop=new CancellationTokenSource();stop.Cancel();
        Assert.Throws<OperationCanceledException>(()=>DicLogImportService.ReadRetainedEmptyDirectoryPaths(f.Root,stop.Token));
    }

    sealed class SourceTree:IDisposable
    {
        public string Root {get;}=Path.Combine(Path.GetTempPath(),"dic-empty-subtree-"+Guid.NewGuid().ToString("N"));
        public SourceTree()=>System.IO.Directory.CreateDirectory(Root);
        public void Directory(string path)=>System.IO.Directory.CreateDirectory(Path.Combine(Root,path.Replace('/',Path.DirectorySeparatorChar)));
        public void File(string path,int length){string target=Path.Combine(Root,path.Replace('/',Path.DirectorySeparatorChar));System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);System.IO.File.WriteAllBytes(target,new byte[length]);}
        public void Dispose()=>System.IO.Directory.Delete(Root,true);
    }
}
