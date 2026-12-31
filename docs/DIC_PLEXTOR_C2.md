# Plextor C2 interpolation alternatives

When the DIC C2 error log reports affected sectors, the rebuild dialog asks whether to create both versions. Cancel continues the ordinary rebuild without this recipe. The supported reproduction remains a bounded stereo-interpolation hypothesis; it is not applied to arbitrary C2 faults without a target match.

If the associated `.c2` file is missing, the app reports its exact expected filename instead of offering error reproduction. The corrected rebuild remains available. Logs without this fault do not require a C2 bitmap. The recovery API throws `FileNotFoundException` before modifying any output when the required bitmap is missing.

Alignment is selected from the accompanying `.c2`, `_disc.txt`, `_drive.txt`, bitmap length and build-named command file. Known native bitmap latencies are ASUS BW-16D1HT (0), Plextor Premium/Premium2, PX-708A/708A2/704A/320A and PX-W4012A/S/TA/TS, W4824A, W5224A (294), and Plextor PX-712A/714A/716A/716AL/755A/760A (295). One bitmap byte corresponds to eight raw main-channel bytes. These are C2 latencies, not audio read offsets.

| DIC source era | Bitmap interpretation |
| --- | --- |
| 2021-01-02 through 2022-10-31 | Shifted and byte-rounded bitmap; retain the sub-byte rounding correction and the older writer's uncompensated 295-versus-294 latency. |
| 2022-11-02 through 2023-03-29 | Unshifted bitmap; map its first read LBA and combined offset into the output image, retaining the uncompensated drive latency. |
| 2023-03-31 through the traced 2026-12-07 build range | Unshifted bitmap with writer-applied drive latency. Honor known firmware initialization and explicit `/c2` stream-offset settings. |

Builds dated on either transition day retain both source-supported interpretations when the bitmap length permits them; identical interpretations are deduplicated. Missing firmware may require the two documented initialization paths (native offset or default zero). This is a small evidence-bounded candidate set, not an arbitrary offset search. Unknown drives/builds, conflicting build or combined-offset evidence, unsupported read modes, nonzero track origins and incompatible bitmap lengths decline explicitly. `/be`, pregap, reverse and multisession layouts require separate origin evidence and are not inferred here. Large combined offsets beyond sixteen raw sectors and more than 64 logged faults are outside this bounded recipe.

The mapper reads neighbouring bitmap records, maps individual bits to absolute output byte positions, then groups them by destination raw sector. This permits record-boundary crossings and C2-log LBAs differing from the affected BIN LBAs. CRC32 rejects wrong alignment candidates before another full image is written; size and every supplied MD5/SHA-1/CRC32 still decide acceptance, with at least MD5 or SHA-1 required.

Where DIC logs `Rewrote .scm[...] .c2[...]` with complete sector-sized ranges, those exact seek addresses override the inferred stream origin for the rewritten bitmap bytes. Chronologically later rewrites win on overlapping ranges. The writer/native drive-latency difference remains separate. This handles legacy rereads that use a different origin from the bitmap's initial sequential write; incomplete or out-of-image rewrite ranges are not inferred.

The input affected Mode 1 sector must have canonical EDC/ECC and 24 C2-marked bytes forming complete stereo samples. Signed little-endian stereo interpolation runs in the scrambled domain with floor rounding; EDC/ECC remain unchanged to reproduce the drive error.

If the file-based rebuild differs outside the error sector, the selected cooked ISO donor can supply a complete candidate, including system-area, metadata, slack and post-volume bytes. The donor must match the rebuilt PVD and track length, and the entire EccEdc map must confirm Mode 1. Complete raw captures from DIC override generated framing. This does not promote the ISO into captured raw evidence: all supplied target hashes still decide acceptance.

A temporary corrupt candidate is accepted only after its full size and every supplied target hash match, with MD5 or SHA-1 required. The original rebuild is then retained as `.corrected-<unique-id>.bin`; the requested output becomes the verified corrupt BIN. The corrected alternative represents the data before this interpolation and has no claim to match the erroneous target or to be a separately verified original pressing. Existing alternatives are never overwritten. Unsupported builds, noncanonical input and hash failures leave the rebuilt output unchanged.
