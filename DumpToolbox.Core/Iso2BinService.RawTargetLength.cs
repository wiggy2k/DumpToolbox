namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    /// <summary>Bounded raw data-track length candidates, committed only after all target hashes match.</summary>
    private async Task<Iso2BinTargetVerification?> TryRawTargetLengthAsync(string baseline, HashTarget target,
        bool allowProfiles, IProgress<string>? activity, CancellationToken token)
    {
        long sourceBytes = new FileInfo(baseline).Length;
        long sourceSectors = sourceBytes / RawSectorSize, targetSectors = target.Size / RawSectorSize;
        long delta = targetSectors - sourceSectors;
        if (sourceBytes % RawSectorSize != 0 || delta == 0 || Math.Abs(delta) > 155 ||
            targetSectors <= 0 || targetSectors - 1 > MaxCdLba ||
            target.NormalizedMd5 is null && target.NormalizedSha1 is null)
            return null;

        string candidate = baseline + ".target-length-" + Guid.NewGuid().ToString("N");
        string cooked = candidate + ".iso";
        try
        {
            if (delta < 0)
            {
                activity?.Report($"Raw target is {-delta:N0} sector(s) shorter. Testing an unchanged prefix; the source is preserved and every target hash must match.");
                await using (var input = OpenRead(baseline, FileOptions.Asynchronous | FileOptions.SequentialScan, 65536))
                await using (var output = OpenNewOutput(candidate, 65536))
                {
                    var buffer = new byte[RawSectorSize * BatchSectors];
                    for (long left = target.Size; left > 0;)
                    {
                        int count = (int)Math.Min(left, buffer.Length);
                        await ReadExactlyAsync(input, buffer.AsMemory(0, count), token);
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                        left -= count;
                    }
                }
                var prefix = await VerifyRawTargetAsync(candidate, 0, target, token);
                if (prefix.Matched)
                {
                    token.ThrowIfCancellationRequested();
                    File.Move(candidate, baseline, true);
                    activity?.Report("Raw target-length prefix matched size and every supplied target hash.");
                    return prefix;
                }
                DeleteQuietly(candidate);
            }

            // An explicit CUE XA sidecar remains a constraint. An exact prefix
            // retains its fields, but projection must not replace that map.
            if (!allowProfiles) return null;

            var validation = await ValidateRawRangeAsync(baseline, 0, sourceSectors, token);
            bool mode1 = validation.Mode1 == sourceSectors;
            if ((!mode1 && validation.Mode2Form1 != sourceSectors) || validation.BadSync != 0 ||
                validation.BadAddress != 0 || validation.AddressBase != 0 || validation.DuplicateXaMismatch != 0)
                return null;

            // Form 2 frames are excluded: their additional 276 payload bytes
            // cannot be represented by a cooked 2048-byte projection.
            activity?.Report($"Testing canonical {(mode1 ? "Mode 1" : "Mode 2 Form 1")} framing at the target length ({delta:+#;-#} sector(s)); every supplied target hash is required.");
            await using (var input = OpenRead(baseline, FileOptions.Asynchronous | FileOptions.SequentialScan, 65536))
            await using (var output = OpenNewOutput(cooked, 65536))
            {
                var sector = new byte[RawSectorSize];
                for (long lba = 0; lba < sourceSectors; lba++)
                {
                    await ReadExactlyAsync(input, sector, token);
                    await output.WriteAsync(sector.AsMemory(mode1 ? 16 : 24, CookedSectorSize), token);
                }
            }
            await ConvertAsync(cooked, candidate, mode1 ? Iso2BinModeSelection.Mode1 : Iso2BinModeSelection.Mode2Form1,
                target: target, activity: activity, cancellationToken: token, tryTargetProfiles: allowProfiles);
            var result = await VerifyRawTargetAsync(candidate, 0, target, token);
            if (!result.Matched) return null;
            token.ThrowIfCancellationRequested();
            File.Move(candidate, baseline, true);
            activity?.Report("Raw target-length framing recovery matched size and every supplied target hash.");
            return result;
        }
        finally
        {
            DeleteQuietly(candidate);
            DeleteQuietly(cooked);
        }
    }
}
