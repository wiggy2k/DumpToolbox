# CDI2BIN

CDI2BIN converts Padus DiscJuggler `.cdi` images. It does not refer to the Philips CD-i platform or filesystem.

## Supported containers and sectors

DiscJuggler 2.0, 3.0 and 3.5 descriptors are parsed with bounds checking.

| Stored sector | Output behaviour |
| --- | --- |
| 2048-byte Mode 1 | Rebuilt as raw Mode 1 |
| 2048-byte Mode 2 | Rebuilt as Mode 2 Form 1 |
| 2336-byte Mode 2 | Preserved body with a generated 16-byte raw header |
| 2352-byte audio/data | Copied unchanged |
| 2368-byte RAW-PQ | First 2352 bytes copied; PQ tail is not expanded |
| 2448-byte RAW-P-W | First 2352 bytes copied; optional 96-byte SUB tail |

Unknown RAW-PQ/P-W mode values are accepted only when complete payload geometry determines one unique sector size.

## Sessions, pregaps and DVD images

Both CD conversion modes omit the stored first-track pregap and its subchannel frames. Track 1 starts at `INDEX 01 00:00:00`. Later pregaps retain their `INDEX 00` and `INDEX 01` entries. CDI2BIN adjusts CUE times and stores session and original LBA details in `REM` lines.

A CDI is treated as DVD only when it is a single native 2048-byte Mode 1 track beyond normal CD capacity. That payload is written as ISO. This conservative rule avoids misclassifying ordinary data CDs.

## Redumper-style output

Leave **Redumper-style output** unchecked to preserve stored raw sectors, including those with invalid checksums. Enable it to replace sectors that fail the stored EDC check in Mode 1 or Mode 2 Form 1.

Choose **Error-sector fill** to use `55` (default) or `00`. Each replacement has a new 16-byte sync and address header with the track mode. The selected byte fills all 2,336 remaining bytes, including the EDC and ECC fields.

Audio, Form 2 sectors and sectors with ECC-only faults are unchanged. Cooked sectors have no stored EDC and expand normally. DVD conversion always produces an ISO.

## Conservative failures

Contradictory markers, counts, sector sizes or payload lengths stop conversion. SUB mode rejects PQ-only sources rather than inventing missing R-W channels. Partial outputs are not promoted to final files.
