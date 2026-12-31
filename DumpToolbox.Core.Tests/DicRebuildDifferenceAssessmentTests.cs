namespace DumpToolbox.Core.Tests;
public sealed class DicRebuildDifferenceAssessmentTests
{
 [Theory]
 [InlineData(1,"slack",true)]
 [InlineData(2,"slack",true)]
 [InlineData(1,"live",false)]
 [InlineData(1,"header",false)]
 [InlineData(1,"reserved",false)]
 [InlineData(2,"xa",false)]
 [InlineData(1,"ecc",false)]
 [InlineData(1,"aligned",false)]
 public void RequiresOnlySlackAndDerivedProtection(int mode,string change,bool expected)
 {
  var payload=new byte[2048];new Random(11).NextBytes(payload);var a=new byte[2352];
  if(mode==1)SkeletonResurrectionService.BuildMode1Sector(20,payload,a);else SkeletonResurrectionService.BuildMode2Form1Sector(20,payload,0,0,8,0,a);
  var b=(byte[])a.Clone();int user=mode==1?16:24;
  b[user+(change=="live"?43:100)]^=37;
  if(change=="header")b[14]^=1;
  if(change=="reserved")b[2068]^=1;
  if(change=="xa")b[16]^=1;
  SkeletonResurrectionService.RebuildForm1ProtectionFields(b);
  if(change=="ecc")b[2300]^=1;
  Assert.Equal(expected,DicRebuildDifferenceAssessment.IsOnlyCanonicalFileEndSlackDifference(a,b,change=="aligned"?2048:44));
 }
 [Fact]
 public void RequiresEveryOverlappingOwnerToAgreeOnPartialFileEnd()
 {
  var i=new SkeletonInspectionResult("","",SkeletonImageKind.Raw2352,2352,0,50,[new("/one",10,2092,null,null)],"",0,0);
  Assert.Equal(44,DicRebuildDifferenceAssessment.GetFileEndSlackOffset(i,11));
  Assert.Null(DicRebuildDifferenceAssessment.GetFileEndSlackOffset(i,10));
  Assert.Null(DicRebuildDifferenceAssessment.GetFileEndSlackOffset(i,12));
  Assert.Null(DicRebuildDifferenceAssessment.GetFileEndSlackOffset(i with{Entries=[..i.Entries,new("/overlap",11,2048,null,null)]},11));
  Assert.Null(DicRebuildDifferenceAssessment.GetFileEndSlackOffset(i with{Entries=[new("/split",10,2092,null,null,Extents:[new(10,2048,1,false),new(11,44,1,false)])]},11));
 }
}
