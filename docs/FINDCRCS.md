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

## Outputs and safety

- Matches are written as separate files.
- Optional partials are clearly suffixed and never treated as verified output.
- Source files are read-only.
- Cancellation stops searching without modifying the source.
