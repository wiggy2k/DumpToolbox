namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    // Absence of a recognised Joliet descriptor alone is not proof: a truncated
    // descriptor capture must retain the conservative projection guards.
    internal static bool HasCompletePrimaryOnlyNamespace(SkeletonInspectionResult inspection)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352)) return false;
        try
        {
            using var input = File.OpenRead(inspection.EffectiveSkeletonPath);
            var frame = new byte[inspection.SectorSize]; bool primary = false;
            for (int lba = 16; lba < Math.Min(64, inspection.SectorCount); lba++)
            {
                input.Position = (long)lba * frame.Length;
                if (input.Position + frame.Length > input.Length) return false;
                input.ReadExactly(frame);
                int user = frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 :
                    frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
                if (user < 0 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8) || frame[user + 6] != 1)
                    return false;
                byte type = frame[user];
                if (type == 255) return primary;
                if (type == 2 || type > 3) return false;
                if (type == 1) primary = true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }
}
