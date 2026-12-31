using System.Globalization;
using System.Text.RegularExpressions;
namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
 internal static byte[]? ParseMode1ReservedBytes(string line)
 {
  var bytes=new byte[8];var seen=new bool[8];
  foreach(Match m in Regex.Matches(line,@"\[0x(?<offset>81[4-9ab])\]:\s*(?:0x)?(?<value>[0-9a-f]{2})(?![0-9a-f])",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
  {
   int i=int.Parse(m.Groups["offset"].Value,NumberStyles.HexNumber,CultureInfo.InvariantCulture)-0x814;
   if(seen[i])return null;
   bytes[i]=byte.Parse(m.Groups["value"].Value,NumberStyles.HexNumber,CultureInfo.InvariantCulture);seen[i]=true;
  }
  return seen.All(x=>x)?bytes:null;
 }
}
