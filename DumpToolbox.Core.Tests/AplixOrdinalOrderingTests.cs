namespace DumpToolbox.Core.Tests;

public sealed class AplixOrdinalOrderingTests
{
    private const string Preparer="CDWRITER(TM) ISO 9660 FORMATTER VERSION 3.00 RELEASE 3.20, APLIX CORPORATION, TOKYO, JAPAN";

    [Theory]
    [InlineData("",Preparer,true)]
    [InlineData("","cdwriter(tm) iso 9660 formatter version 3.00 release 3.20, aplix corporation, tokyo, japan",true)]
    [InlineData("Another authoring tool",Preparer,false)]
    [InlineData("","Publisher "+Preparer,false)]
    [InlineData("","CDWRITER(TM) ISO 9660 FORMATTER VERSION 3.00 RELEASE 3.21, APLIX CORPORATION, TOKYO, JAPAN",false)]
    [InlineData("","CDWRITER(TM) ISO 9660 FORMATTER VERSION 2.00 RELEASE 3.20, APLIX CORPORATION, TOKYO, JAPAN",false)]
    public void OnlyCapturedSupportedFormatterSelectsOrdinalOrder(string app,string preparer,bool expected)
        => Assert.Equal(expected,DicLogImportService.HasAplixCdWriterOrdinalOrderingEvidence(new("",app,preparer)));
}
