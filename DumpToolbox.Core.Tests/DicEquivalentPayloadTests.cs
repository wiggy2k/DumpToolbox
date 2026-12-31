namespace DumpToolbox.Core.Tests;
public sealed class DicEquivalentPayloadTests
{
    [Theory]
    [InlineData(".RR_MOVED", false)]
    [InlineData("RR_MOVED", false)]
    [InlineData(".RR_MOVED", true)]
    [InlineData("OTHER", false)]
    public void RelocatedRockRidgePayloadsRequireAgreementAcrossAllLeafCandidates(string container, bool differentBytes)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var files = new List<FileInfo>(); var paths = new Dictionary<string,string>();
            for (int n=0;n<2;n++) { string file=Path.Combine(root,$"file{n}");File.WriteAllBytes(file,[(byte)(differentBytes?n:7)]);files.Add(new(file));paths[file]=$"Applications/Version{n}/Package/Resources/postinstall"; }
            var e=new SkeletonContentEntry($"/{container}/RESOURCES/POSTINSTALL.",20,1,null,null,RequiresSource:true);
            var i=new SkeletonInspectionResult("unused","",SkeletonImageKind.Cooked2048,2048,0,32,[e],"",0,0,SkeletonSourceKind.DiscImageCreator);
            var matches=new Dictionary<string,SkeletonSourceMatch>();
            SkeletonResurrectionService.MatchEquivalentDicPayloads(i,matches,files.ToArray(),paths,new Dictionary<string,string>{{container+"/RESOURCES","Unrelated"}},default);
            Assert.Equal(container!="OTHER"&&!differentBytes?1:0,matches.Count);
            if(matches.Count>0)Assert.Null(matches[e.Path].SourceRelativePath);
        }
        finally {Directory.Delete(root,true);}
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OpaqueHashesRequireIdenticalBytesAndTimestamp(bool differentBytes, bool differentTime)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); try
        {
            var time = new DateTimeOffset(2020, 1, 1, 12, 0, 0, TimeSpan.Zero); var files = new List<FileInfo>(); var paths = new Dictionary<string, string>(); for (int n = 0; n < 2; n++) { string file = Path.Combine(root, $"d_name{n}.jpg"); File.WriteAllBytes(file, Enumerable.Repeat((byte)(differentBytes ? n : 7), 12).ToArray()); File.SetLastWriteTimeUtc(file, (differentTime ? time.AddHours(2) : time).UtcDateTime); files.Add(new(file)); paths[file] = "Media/Images/" + Path.GetFileName(file); }
            var e = new SkeletonContentEntry("/MEDIA/IMAGES/D_ABCD~1.JPG", 20, 12, null, null) { RequiresSource = true, RecordingTime = time }; var i = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Cooked2048, 2048, 0, 32, [e], "", 0, 0, SkeletonSourceKind.DiscImageCreator); var matches = new Dictionary<string, SkeletonSourceMatch>(); SkeletonResurrectionService.MatchEquivalentDicPayloads(i, matches, files.ToArray(), paths, new Dictionary<string, string> { { "MEDIA/IMAGES", "Media/Images" } }, default); Assert.Equal(!differentBytes && !differentTime ? 1 : 0, matches.Count); if (matches.Count > 0) { Assert.Null(matches[e.Path].SourceRelativePath); Assert.True(DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(matches[e.Path])); }
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollidingDirectoryAliasesProveOnlyEquivalentPayloads(bool differentBytes)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); try
        {
            var files = new List<FileInfo>(); var paths = new Dictionary<string, string>(); for (int n = 0; n < 2; n++) { string file = Path.Combine(root, $"file-{n}.dat"); File.WriteAllBytes(file, Enumerable.Repeat((byte)(differentBytes ? n : 9), 12).ToArray()); files.Add(new(file)); paths[file] = $"Docs/Long Folder {(n == 0 ? 'A' : 'B')}/Images/arrow.gif"; }
            var e = new SkeletonContentEntry("/DOCS/LONGFOL1/IMAGES/ARROW.GIF", 20, 12, null, null) { RequiresSource = true }; var i = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Cooked2048, 2048, 0, 32, [e], "", 0, 0, SkeletonSourceKind.DiscImageCreator); var matches = new Dictionary<string, SkeletonSourceMatch>(); SkeletonResurrectionService.MatchEquivalentDicPayloads(i, matches, files.ToArray(), paths, new Dictionary<string, string>(), default); Assert.Equal(differentBytes ? 0 : 1, matches.Count); if (matches.Count > 0) Assert.Null(matches[e.Path].SourceRelativePath);
        }
        finally { Directory.Delete(root, true); }
    }
}

