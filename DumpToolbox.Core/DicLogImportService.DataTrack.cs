namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal sealed record DicDataTrackTarget(int Number, long StartLba, long Size, int SectorSize,
        string Name, string Crc32, string Md5, string Sha1, string EvidencePath);

    private static DicDataTrackTarget? SelectDataTrackTarget(DicLogSet logs, DicDiscInfo disc, DicVolumeInfo volume, CancellationToken token)
    {
        foreach (string cuePath in new[] { Path.Combine(logs.Directory, logs.BaseName + "_img.cue"), Path.Combine(logs.Directory, logs.BaseName + ".cue") }.Where(File.Exists))
        {
            var cue = new CueSheetAnalysisService().AnalyzeAsync(cuePath, token).GetAwaiter().GetResult();
            if (!cue.HasAudio) continue;
            var data = cue.Tracks.Where(t => !t.IsAudio).ToArray();
            var targets = new List<DicDataTrackTarget>();
            foreach (var track in data)
            {
                bool combined = cue.Tracks.Select(t => t.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
                var logged = disc.Tracks.SingleOrDefault(t => t.TrackNumber == track.Number);
                long? start = combined ? cue.Tracks[0].Number == track.Number ? 0 : track.Index00Frames ?? track.Index01Frames
                    : track.Index00Frames is not null ? logged?.Index0Lba ?? logged?.StartLba ?? logged?.Index1Lba
                        : logged?.Index1Lba ?? logged?.DataStartLba ?? logged?.StartLba;
                if (start is null || start < 0) throw new InvalidDataException("The data track's absolute start could not be established from the CUE/disc logs.");
                var target = ReadTarget(track.Number, start.Value)
                    ?? throw new InvalidDataException($"Neither DAT nor mainInfo supplies a unique length/hash record for data track {track.Number:00}; whole-disc hashes cannot verify a track-only output.");
                targets.Add(target);
            }
            return Select(targets);
        }
        if (disc.Tracks.Any(t => t.IsAudio))
        {
            var data = disc.Tracks.Where(t => !t.IsAudio && t.Mode is 1 or 2).ToArray();
            var targets = new List<DicDataTrackTarget>();
            foreach (var track in data)
            {
                long? start = track.Index0Lba ?? track.StartLba ?? track.Index1Lba ?? track.DataStartLba;
                if (start is null) throw new InvalidDataException("The disc logs do not establish the data-track start.");
                targets.Add(ReadTarget(track.TrackNumber, Math.Max(0, start.Value))
                    ?? throw new InvalidDataException("No unique data-track length/hash record is available in DAT or mainInfo."));
            }
            return Select(targets);
        }
        return null;

        DicDataTrackTarget Select(List<DicDataTrackTarget> targets)
        {
            if (targets.Count == 1) return targets[0];
            // Repeated descriptor probes in later tracks can refer back to the
            // same earlier filesystem. Its path table and payload extents select
            // the containing track; isolated descriptor copies do not.
            var spans = volume.PrimaryPathTableRecords.Select(record => (Lba: (long)record.ExtentLba, Sectors: 1L))
                .Concat(volume.Files.Where(file => file.DataLength > 0)
                    .Select(file => (file.ExtentLba, (file.DataLength - 1) / 2048 + 1))).ToArray();
            return SelectUniqueContainingDataTrack(targets, spans)
                ?? throw new InvalidDataException("The logged ISO filesystem does not fit exactly one CUE/DAT data track; a track-only rebuild cannot be selected safely.");
        }

        DicDataTrackTarget? ReadTarget(int number, long start)
        {
            foreach (string path in new[] { logs.DatPath, logs.MainInfoPath }.OfType<string>())
            {
                var target = ReadDataTrackDat(path, number, start, token);
                if (target is not null) return target;
            }
            return null;
        }
    }

    internal static DicDataTrackTarget? SelectUniqueContainingDataTrack(
        IReadOnlyList<DicDataTrackTarget> targets, IReadOnlyList<(long Lba, long Sectors)> spans)
    {
        if (spans.Count == 0 || spans.Any(span => span.Lba < 0 || span.Sectors <= 0)) return null;
        var eligible = targets.Where(target => target.SectorSize is 2048 or 2352 && target.Size > 0 &&
            target.Size % target.SectorSize == 0 && spans.All(span => span.Lba >= target.StartLba &&
                span.Sectors <= target.Size / target.SectorSize &&
                span.Lba - target.StartLba <= target.Size / target.SectorSize - span.Sectors)).ToArray();
        return eligible.Length == 1 ? eligible[0] : null;
    }

    internal static DicDataTrackTarget? ReadDataTrackDat(string path, int trackNumber, long startLba, CancellationToken token)
    {
        var candidates = new List<DicDataTrackTarget>();
        foreach (string line in File.ReadLines(path))
        {
            token.ThrowIfCancellationRequested();
            foreach (System.Text.RegularExpressions.Match match in DatRomRegex.Matches(line))
            {
                string name = match.Groups["name"].Value;
                var number = System.Text.RegularExpressions.Regex.Match(name, @"(?:^|[\s(_-])Track[\s_-]*0*(?<n>[0-9]+)(?=[\s)._-]|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!number.Success || !int.TryParse(number.Groups["n"].Value, out int n) || n != trackNumber) continue;
                long size = long.Parse(match.Groups["size"].Value, System.Globalization.CultureInfo.InvariantCulture);
                int sectorSize = name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ? 2048 :
                    name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".img", StringComparison.OrdinalIgnoreCase) ? 2352 : 0;
                if (sectorSize == 0 || size <= 0 || size % sectorSize != 0) continue;
                candidates.Add(new(trackNumber, startLba, size, sectorSize, name,
                    match.Groups["crc"].Value, match.Groups["md5"].Value, match.Groups["sha1"].Value, path));
            }
        }
        return candidates.Count == 1 ? candidates[0] : null;
    }
}
