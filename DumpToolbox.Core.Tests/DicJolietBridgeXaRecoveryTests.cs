namespace DumpToolbox.Core.Tests;

public sealed class DicJolietBridgeXaRecoveryTests
{
    [Theory]
    [InlineData(1,"success")][InlineData(2,"success")]
    [InlineData(1,"md5")][InlineData(2,"sha1")]
    [InlineData(1,"capture")][InlineData(2,"source")]
    [InlineData(1,"partial")][InlineData(2,"raw")]
    public async Task JointOrderingAndXaRequiresEveryHashAndProtectedEvidence(int mode,string fault)
    {
        using var f=await DicKnownEmptyAaRecoveryTests.Fixture.Create(mode,"native-order-bridge",nativeVersioned:true,repeatedPrimary:true);
        var inspection=f.Inspection;
        if(fault=="md5") inspection=inspection with {ExpectedImageMd5=new string('0',32)};
        if(fault=="sha1") inspection=inspection with {ExpectedImageSha1=new string('0',40)};
        if(fault=="capture") inspection=inspection with {DicExactMainInfoLbas=new HashSet<long>{30}};
        if(fault=="source") f.Matches.Remove(f.Matches.Keys.First());
        if(fault=="partial") f.PartialAt(34);
        if(fault=="raw") inspection=inspection with {NoEdcLbas=new HashSet<long>{30}};
        var before=File.ReadAllBytes(f.Image);var messages=new List<string>();
        var result=await new DicJolietBridgeXaRecoveryService().TryRecoverAsync(inspection,f.Image,f.Matches,f.Sources,f.Current,f.Baseline,new ProgressSink(messages));
        Assert.True((result is not null)==(fault=="success"),string.Join(" | ",messages));
        Assert.Equal(fault=="success"?File.ReadAllBytes(f.Target):before,File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetFiles(f.Root,"*.native-order-candidate"));
    }
    private sealed class ProgressSink(List<string> messages):IProgress<string>{public void Report(string s)=>messages.Add(s);}
}
