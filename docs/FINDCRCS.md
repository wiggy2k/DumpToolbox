# FindCRCs

FindCRCs locates and extracts known files from a larger source image by CRC32, with MD5 verification when supplied.

## Inputs

- A source image or binary file.
- Hash targets pasted as Redump rows, `SIZE CRC32 [MD5] [SHA1]`, or XML DAT content.
- A Redump disc URL or numeric disc ID. DumpToolbox imports the public BIN rows and downloads the companion CUE when available.
- An optional CUE for track geometry and audio-edge recovery.

XML DAT `<rom>` entries require `size` and `crc`; `name`, `md5`, and `sha1` are retained. CUE entries in a DAT are ignored because they are metadata rather than payload targets.

## Search behaviour

- Searches every byte by default, or only 2352-byte CD-sector boundaries when alignment is enabled.
- Uses rolling CRC32 for candidate discovery and verifies MD5 before accepting a candidate when an MD5 is present.
- Supports 64-bit offsets and streams the source rather than loading it into memory.
- Tests the exact end of the previous match first for sequential targets.
- Extracts verified matches beside the source image using the supplied filename where possible.

## Audio-edge recovery

Enable **Attempt to fix under-dumped Audio edges** for incomplete first or final audio tracks, including full-length tracks with unwanted bytes at their outside edge. A CUE normally identifies audio tracks and supplies their physical boundaries. A no-CUE fallback is limited to the safe two-target case where exactly one target is already verified and the source boundary proves the other extent.

DumpToolbox may:

1. test replacing the first audio track's prefix or the last audio track's suffix with zeros while keeping its target size;
2. add the exact missing amount as digital zero silence;
3. shift an exact-sized track within zero bytes already verified at its edges;
4. derive the CRC32 of a missing prefix or suffix and search the source for it;
5. save bounded `.partial` candidates for manual inspection when requested.

The zero-replacement search checks every byte boundary, including boundaries inside a stereo sample or CD sector. It streams the track in linear time and only writes CRC candidates, rather than hashing a complete file for every possible boundary. Adjacent verified tracks and the source boundaries must establish the candidate window. A target MD5 or SHA-1 is required, and size, CRC32, MD5 and SHA-1 must all match when supplied. The recovered file is saved separately; the source and neighbouring tracks are unchanged. Saving partials is optional and is not needed for this recovery.

Missing non-zero audio is never invented. Every automatic repair must reproduce the target CRC32 and MD5 when supplied.

## Mixed-mode Track 02 pregaps

With a mixed-mode CUE, DumpToolbox can account for Track 02 pregaps that differ from the usual 150 frames. It can correct recognised empty raw data sectors, test a Track 03-anchored Track 02 boundary, and evaluate whole-sector pregap rebalancing. Geometry alone is never accepted as proof; the complete target hashes must verify.

When **Attempt to fix under-dumped Audio edges** is enabled, importing a Redump disc ID or URL automatically selects **Recover Track 2 pregap sectors** for the same scan if the downloaded mixed-mode CUE has an audio Track 02 with a file-backed pregap. A synthetic PREGAP alone does not qualify. For a manually loaded CUE, select the option yourself.

When Track 03 matches, FindCRCs counts back by the target length to locate Track 02. It can restore Mode 0 sectors from silence or change the encoding of recognized Mode 0 sectors. It preserves other audio and data. The address uses the disc sector position, independent of the audio offset. Recovery requires CRC32 and at least one of MD5 or SHA-1. Every supplied hash must match.

Leave **Mode 0 layout** empty for automatic search. FindCRCs checks all four encodings independently for the first 12 eligible sectors, including the option to skip individual positions within the first 10. It also checks patterns repeating every one to four sectors and a single encoding change within the first 450 eligible sectors.

For a specific layout, enter one token per sector from the start of Track 02, separated by spaces or commas. Use as many positions as needed within the file-backed pregap. Later sectors remain unchanged.

| Token | Scrambling | Address |
|---|---|---|
| Z | Off | Zero |
| M | Off | Disc MSF |
| SZ | On | Zero |
| SM | On | Disc MSF |
| - | Keep original sector | Unchanged |

For example, **SZ Z - SM** restores two zero-address sectors, preserves the third sector and writes the fourth with a scrambled disc address.

## Outputs and safety

- Matches are written as separate files.
- Optional partials are clearly suffixed and never treated as verified output.
- Source files are read-only.
- Cancellation stops searching without modifying the source.
