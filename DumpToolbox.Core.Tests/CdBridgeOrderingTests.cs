namespace DumpToolbox.Core.Tests;

public sealed class CdBridgeOrderingTests
{
    [Fact]
    public void CdBridgePublisherPreparerRequiresGeometryAndCompleteLiteralOrderEvidence()
    {
        var identity = new IsoMasteringIdentity("CD-RTOS CD-BRIDGE", "", "Publisher");
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> records =
            [[(1, "initial", "INITIAL"), (2, "Movie", "MOVIE")]];
        Assert.True(DicLogImportService.HasCdBridgeStableAliasOrderingEvidence(identity, true, true, true, records));
        Assert.False(DicLogImportService.HasCdBridgeStableAliasOrderingEvidence(identity with { ApplicationId = "Known Writer" }, true, true, true, records));
        Assert.False(DicLogImportService.HasCdBridgeStableAliasOrderingEvidence(identity with { SystemId = "Other" }, true, true, true, records));
        Assert.False(DicLogImportService.HasCdBridgeStableAliasOrderingEvidence(identity, false, true, true, records));
        Assert.False(DicLogImportService.HasCdBridgeStableAliasOrderingEvidence(identity, true, false, true, records));
        Assert.False(DicLogImportService.HasCdBridgeStableAliasOrderingEvidence(identity, true, true, false, records));
        Assert.False(DicLogImportService.HasCdBridgeStableAliasOrderingEvidence(identity, true, true, true,
            [[(2, "initial", "INITIAL"), (1, "Movie", "MOVIE")]]));
    }

    [Theory]
    [InlineData("STOMP RECORDNOW MAX - BUILD 4.5.000",true)]
    [InlineData("PRASSI PRIMODVD 2.0 - BUILD 2.0.745",true)]
    [InlineData("PRASSI PRIMODVD 2.0 - BUILD 2.0.753",true)]
    [InlineData("PRASSI PRIMOCD PLUS 2.0 - BUILD 2.0.753",false)]
    [InlineData("PRASSI PRIMODVD 2.0 - BUILD 2.0.837",true)]
    [InlineData("SONIC RECORDNOW MAX - BUILD 4.60.000",false)]
    [InlineData("STOMP RECORDNOW MAX - BUILD 4.60.000",false)]
    [InlineData("PRASSI PRIMODVD 2.0 - BUILD 2.0.930",false)]
    public void SupplementaryParentTimestampConventionRequiresObservedWriterBuild(string app,bool expected)
        => Assert.Equal(expected,DicLogImportService.UsesSelfTimeForSupplementaryParent(new("",app,"")));

    [Fact]
    public void AnonymousXaPackedFingerprintRequiresEveryIdentityAndGeometryGuard()
    {
        var blank=new IsoMasteringIdentity("","","");
        Assert.True(DicLogImportService.HasAnonymousXaPackedFingerprint(blank,true,34,true));
        Assert.False(DicLogImportService.HasAnonymousXaPackedFingerprint(new("Named system","",""),true,34,true));
        Assert.False(DicLogImportService.HasAnonymousXaPackedFingerprint(new("","Named app",""),true,34,true));
        Assert.False(DicLogImportService.HasAnonymousXaPackedFingerprint(new("","","Named preparer"),true,34,true));
        Assert.False(DicLogImportService.HasAnonymousXaPackedFingerprint(blank,false,34,true));
        Assert.False(DicLogImportService.HasAnonymousXaPackedFingerprint(blank,true,48,true));
        Assert.False(DicLogImportService.HasAnonymousXaPackedFingerprint(blank,true,34,false));
    }

    [Theory]
    [InlineData("A;1", "B;1", true)]
    [InlineData("A", "B", false)]
    [InlineData("A;1", "B", null)]
    [InlineData("A;2", "B;2", null)]
    [InlineData("A", null, null)]
    public void PrimaryVersionInferenceRequiresCompleteConsistentIdentifiers(string first, string? second, bool? expected)
        => Assert.Equal(expected, DicLogImportService.InferPrimaryFileVersionPolicy([first, second]));

    [Fact]
    public void PathTableAliasOrderCanDifferFromDirectoryRecordOrder()
    {
        var identity = new IsoMasteringIdentity("Publisher system", "", "");
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> records =
            [[(1, "English", "ENGLISH"), (2, "directx", "DIRECTX")]];
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> table =
            [[(1, "directx", "DIRECTX"), (2, "English", "ENGLISH")]];
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(identity, false, true, true, records, true));
        Assert.True(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(identity, false, true, true, table, true));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(identity, false, true, false, table, true));
    }

    [Fact]
    public void WinIsoRequiresItsPointerAndDescriptorFingerprint()
    {
        var identity = new IsoMasteringIdentity("", "", "WinISO software");
        var pvd = new byte[2048]; var svd = new byte[2048];
        pvd[140] = pvd[144] = 19; svd[140] = 20; svd[156] = 34; "%/E"u8.CopyTo(svd.AsSpan(88));
        Assert.True(DicLogImportService.HasWinIsoRewriteFingerprint(identity,pvd,svd));
        Assert.False(DicLogImportService.HasWinIsoRewriteFingerprint(new("","","Other Writer"),pvd,svd));
        pvd[144] = 0; Assert.False(DicLogImportService.HasWinIsoRewriteFingerprint(identity,pvd,svd));
        pvd[144] = 19; svd[151] = 21; Assert.False(DicLogImportService.HasWinIsoRewriteFingerprint(identity,pvd,svd));
    }

    [Fact]
    public void StableAsciiEvidenceDoesNotInferAnEncodingForRenamedCaseNeutralNames()
    {
        var identity = new IsoMasteringIdentity("", "", "");
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> records =
            [[(1,"bgm","BGM"),(2,"Default.ini","DEFAULT.INI"),(3,"お読み下さい.txt","README.TXT")]];
        Assert.True(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(identity,false,true,true,records));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(new("Publisher system","",""),false,true,true,records));
        Assert.True(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(new("Publisher system","",""),false,true,true,records,true));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(new("Publisher system","Known Writer",""),false,true,true,records,true));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(new("Publisher system","","Known Preparer"),false,true,true,records,true));
        Assert.True(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(new("Publisher system","","A preparer"),false,true,true,records,true,true));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(new("Publisher system","Known Writer","A preparer"),false,true,true,records,true,true));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(new("Publisher system","","A preparer"),false,true,false,records,true,true));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(identity,false,true,false,records));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(new("","Known Writer",""),false,true,true,records));
        Assert.False(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(identity,false,true,true,
            [[(1,"bgm","BGM"),(2,"Default.ini","DEFAULT.INI"),(3,"é.txt","UNKNOWN.TXT")]]));
        Assert.True(DicLogImportService.HasUnbrandedStableAliasOrderingEvidence(identity,false,true,true,
            [records[0],[(1,"Contents4.html","CONTE~A4.HTM"),(2,"Contents0.html","CONTE~Z9.HTM")]]));
    }

    [Fact]
    public void ShiftJisRequiresLoggedAliasesAndDiscriminatingCompleteOrder()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var encoding = System.Text.Encoding.GetEncoding(932);
        string Alias(string name) => System.Text.Encoding.Latin1.GetString(encoding.GetBytes(name));
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> records =
            [[(1,"琴枝.ncl",Alias("琴枝.NCL")),(2,"奈美枝.ncl",Alias("奈美枝.NCL")),(3,"明.ncl",Alias("明.NCL"))]];
        Assert.True(DicLogImportService.HasShiftJisOrderingEvidence(true, records));
        Assert.False(DicLogImportService.HasShiftJisOrderingEvidence(false, records));
        Assert.False(DicLogImportService.HasShiftJisOrderingEvidence(true,
            [[(1,"琴枝.ncl","UNKNOWN.NCL"),(2,"奈美枝.ncl",Alias("奈美枝.NCL"))]]));
        Assert.False(DicLogImportService.HasShiftJisOrderingEvidence(true,
            [[(2,"琴枝.ncl",Alias("琴枝.NCL")),(1,"奈美枝.ncl",Alias("奈美枝.NCL"))]]));
        Assert.True(DicLogImportService.HasShiftJisOrderingEvidence(true,
            [records[0],[(1,"読んてﾞネ.txt",Alias("読んでネ.TXT")),(2,"ﾐｷ_100a.bmp",Alias("ﾐｷ_100A.BMP"))]]));
        Assert.False(DicLogImportService.HasShiftJisOrderingEvidence(true,
            [records[0],[(1,"😀.txt","UNKNOWN.TXT")]]));
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(5, false)]
    public void LegacyAliasesMustProveAUniqueEncodingAndCompleteCharacters(int prefixBytes, bool accept)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var encoding = System.Text.Encoding.GetEncoding(932);
        string alias = System.Text.Encoding.Latin1.GetString(encoding.GetBytes("うまくいかない").AsSpan(0,prefixBytes)) + "~1.TXT";
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> records =
            [[(1,"autorun.inf","AUTORUN.INF;1"),(2,"ReadMe.txt","README.TXT;1"),(3,"うまくいかない.txt",alias)]];
        Assert.Equal(accept,DicLogImportService.HasUnbrandedLegacyOrderingEvidence(new("","",""),false,true,true,records));
        Assert.False(DicLogImportService.HasUnbrandedLegacyOrderingEvidence(new("","Known Writer",""),false,true,true,records));
        Assert.False(DicLogImportService.HasUnbrandedLegacyOrderingEvidence(new("","",""),false,false,true,records));
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> projected =
            [records[0],[(1,"Havok.x32","HAVOK.X32"),(2,"Havok Quick Start Guide","HAVOKQ~1")]];
        Assert.Equal(accept,DicLogImportService.HasUnbrandedLegacyOrderingEvidence(new("","",""),false,true,true,projected));
        Assert.False(DicLogImportService.HasUnbrandedLegacyOrderingEvidence(new("","",""),false,true,true,
            [records[0],[(1,"Havok.x32","HAVOK.X32"),(2,"Havok Quick Start Guide","OTHER~1")]]));
    }

    [Fact]
    public void UnbrandedAsciiInferenceRequiresCompleteUnambiguousOrderingEvidence()
    {
        var identity = new IsoMasteringIdentity("", "", "");
        var names = Names((1,"autorun.inf"),(2,"ReadMe.txt"));
        Assert.True(DicLogImportService.HasUnbrandedAsciiOrderingEvidence(identity,false,true,true,names));
        Assert.False(DicLogImportService.HasUnbrandedAsciiOrderingEvidence(identity,true,true,true,names));
        Assert.False(DicLogImportService.HasUnbrandedAsciiOrderingEvidence(identity,false,false,true,names));
        Assert.False(DicLogImportService.HasUnbrandedAsciiOrderingEvidence(identity,false,true,false,names));
        Assert.False(DicLogImportService.HasUnbrandedAsciiOrderingEvidence(new("","Known Writer",""),false,true,true,names));
        foreach(var invalid in new[]{Names((1,"ReadMe.txt"),(2,"autorun.inf")),Names((1,"alpha"),(2,"ALPHA")),
            Names((1,"alpha"),(2,"B"),(3,"日本語")),Names((1,"A"),(2,"B"))})
            Assert.False(DicLogImportService.HasUnbrandedAsciiOrderingEvidence(identity,false,true,true,invalid));
    }

    [Fact]
    public void NumericAliasExplainsVisibleOrderInversionForCdBridgeFingerprint()
    {
        IReadOnlyList<IReadOnlyList<(int Order, string Name, string? PrimaryName)>> records =
            [[(1, "Loader.exe", "LOADER.EXE;1"), (2, "LOADER.WAV", "LOADER.WAV;1"), (3, "Loader.org.EXE", "LOADER~1.EXE;1")]];
        Assert.True(DicLogImportService.HasCdBridgeAliasOrderingEvidence(Identity, true, true, true, records));
        Assert.False(DicLogImportService.HasCdBridgeAliasOrderingEvidence(Identity, false, true, true, records));
        Assert.False(DicLogImportService.HasCdBridgeAliasOrderingEvidence(Identity, true, false, true, records));
        Assert.False(DicLogImportService.HasCdBridgeAliasOrderingEvidence(Identity, true, true, false, records));
        Assert.False(DicLogImportService.HasCdBridgeAliasOrderingEvidence(new("CD-RTOS CD-BRIDGE", "Other Writer", ""), true, true, true, records));
    }

    [Theory]
    [InlineData("UNRELATED~1.EXE")]
    [InlineData("OTHER~1.EXE")]
    [InlineData("LOADER~0.EXE")]
    [InlineData("LOADER~X.EXE")]
    [InlineData("LOADER.EXE")]
    public void AliasSelectionDeclinesUnexplainedOrMalformedInversions(string alias) => Assert.False(
        DicLogImportService.HasCdBridgeAliasOrderingEvidence(Identity, true, true, true,
            [[(1,"LOADER.WAV","LOADER.WAV"),(2,"Loader.org.EXE",alias)]]));

    private static readonly IsoMasteringIdentity Identity = new("CD-RTOS CD-BRIDGE", "", "");
    private static IReadOnlyList<IReadOnlyList<(int Order, string Name)>> Names(params (int, string)[] records) => [records];

    [Fact]
    public void UsesRecordedPositionsWhenEncodingDefaultWouldReorderMixedCaseNames() => Assert.True(
        DicLogImportService.HasCdBridgePrimaryOrderingEvidence(Identity, true, true, true,
            Names((4,"B.TXT"),(2,"alpha.txt"),(8,"charlie.txt"))));

    [Theory]
    [InlineData(false,true,true)] [InlineData(true,false,true)] [InlineData(true,true,false)]
    public void RequiresEveryLayoutFingerprint(bool xa,bool extended,bool mapped) => Assert.False(
        DicLogImportService.HasCdBridgePrimaryOrderingEvidence(Identity,xa,extended,mapped,Names((1,"alpha"),(2,"B"))));

    [Theory]
    [InlineData("OTHER", "", "")] [InlineData("CD-RTOS CD-BRIDGE", "Known Writer", "")]
    [InlineData("CD-RTOS CD-BRIDGE", "", "Known Preparer")]
    public void DoesNotOverrideOtherWriterIdentities(string system,string app,string preparer) => Assert.False(
        DicLogImportService.HasCdBridgePrimaryOrderingEvidence(new(system,app,preparer),true,true,true,Names((1,"alpha"),(2,"B"))));

    [Fact]
    public void RejectsContradictionTiesAndUnknownPositions()
    {
        foreach(var records in new[]{Names((1,"B"),(2,"alpha")),Names((1,"alpha"),(2,"ALPHA")),
            Names((1,"alpha"),(1,"B")),Names((int.MaxValue,"alpha"),(2,"B")), Names((1,"A"),(2,"B"))})
            Assert.False(DicLogImportService.HasCdBridgePrimaryOrderingEvidence(Identity,true,true,true,records));
    }
}
