# ISO2BIN

ISO2BIN expands cooked 2048-byte CD data and validates raw 2352-byte BINs. It supports a single image or a CUE-described mixed-mode layout.

Enter a Redump URL or disc ID in the existing optional target field. The import supplies the selected data track's size and hashes, plus any exact hexadecimal PVD dates published on the page. After a mismatch, ISO2BIN can test those dates together with supported target-length/framing recovery. Supplementary dates are candidates only where the source fields originally mirrored the primary descriptor; a primary-only candidate remains available. Display dates are never converted back into guessed bytes. Acceptance requires size, CRC32 and every supplied MD5/SHA-1, with a strong target hash required for metadata recovery. Source images are preserved.

For a raw Mode 1 source, a bounded terminal check can replace the final one or two sectors with canonical blank Mode 1 frames beyond a consistent ISO volume. It screens the target CRC first, validates allocation boundaries for a survivor, and requires every supplied hash. It preserves all other raw bytes and runs before unclassified frames would prevent broader repair. This can recover a damaged final frame without normalizing the rest of the image.

With optional DIC logs, an implicit EccEdc map does not remove ordinary target-profile candidates. After mapped conversion and native repairs, bounded Mode 1 framing profiles run before file-based rebuilding. Mode 2 retains the established logged file-rebuild route before trying ordinary XA profiles, so an exhaustive search cannot delay a known recovery. Explicitly supplied metadata is retained. Size and every supplied CRC32, MD5 and SHA-1 must match before the fallback replaces the mapped candidate; unsuccessful trials leave it unchanged. Profiles already tested for cooked Form 2 layouts are not repeated.

## DIC logs and hidden protection data

Select the optional DIC logs folder to test native captured-sector repairs before shared file-based rebuilding. A supported Mode 1 MFIMP/MFINT hidden-record layout can additionally recover four address-projected signature payloads, their overwritten following page and a logged blank error block. The generator state is inferred from intact source data, with at least 32 independent complete pages and every remaining applicable page checked before a candidate is formed. Logged addresses and three distinct header/EDC/ECC fault recipes are retained. Exact raw and payload captures remain constraints.

This stage requires the original image's hidden allocation; ordinary extracted files do not contain it. It runs before broader recovery searches, uses no disc IDs or borrowed reference payloads, and accepts a candidate only when its size, CRC32 and every supplied MD5/SHA-1 match. Unsupported layouts and failed hashes leave the ordinary conversion unchanged.

DIC donor scanning uses the same recovery when the supplied donor is cooked. Only the fully verified reconstructed raw copy can supply raw/exactness regions to the DIC rebuild; the original ISO remains unchanged.

After the verified donor supplies metadata, DIC retains it while its actual working-image bytes still match that verified copy. A changed metadata sector invalidates this preservation check. Verified donor evidence is kept separate from native log captures.

For confirmed Mode 1 tracks, native captures can also prove that XA records in the supplied image were replaced by zero padding. This candidate requires a complete Mode 1 map, a captured zeroed `CD-XA001` field and at least four otherwise identical records across two captured directory pages. It clears only recognized 14-byte XA System Use blocks in both source directory trees, retaining record lengths, padding, names, dates, flags and extents. Captured bytes remain authoritative. Size and every supplied target hash must verify before acceptance; an XA marker alone does not select a Mode 2 target when native logs prove Mode 1.

The DIC logs-and-files rebuild also supports Easy CD Creator's cleared-XA record footprint without an image donor. Both native descriptors must declare 48-byte root records, with primary space padding and supplementary zero padding, absent XA markers and uniform fourteen-byte zero tails in native file and directory records. The supplementary tree is generated from Joliet-named source files, keeping that padding in dot, parent, child-directory and file records. Record sizes and directory allocation are recalculated before output verification. No source-image tables or extractor manifest are used, and every supplied whole-image hash must match before the rebuild is reported as verified.

## Raw BIN sources

For a canonical Mode 1 runout with a supplied `RID01` recorder-identity sector, a bounded fallback can restore sparse page counters at 4 KiB intervals in the raw byte stream. It searches aligned phases and initial page numbers inside one 64 KiB window after the standard 150-sector runout, regenerates EDC/ECC, and preserves existing counters, recorder bytes and unrelated payload. Raw and cooked inputs share this fallback. Size and every supplied target hash must match before replacement. The rule does not invent missing recorder identity or unlogged protection data.

Standalone raw data BINs are detected from their sector framing, including files whose size also divides by 2048. Actual Mode bytes take precedence over an XA marker in the filesystem. The sector-mode selector controls cooked inputs; raw tracks retain their modes.

Validation reports sync and address anomalies, Mode 1/Mode 2/Form 2 counts, duplicated XA conflicts, EDC/ECC differences and nonzero Mode 1 reserved fields. Zero Form 2 EDC is an accepted layout. These observations can describe intentional mastering/protection bytes; a target-matching source is copied unchanged.

With no target, raw bytes are copied without normalisation. On a target mismatch, repairs require CRC32 and at least one supplied MD5/SHA-1, and must match every supplied hash. Trials cover framing, inferred address sequences, both XA header copies without changing the payload form, reserved bytes, and Form 2 EDC presence. Nonblank Form 2 sectors retain their full 2324-byte payloads. CRC-screened uniform Form 1 XA submodes retain existing file/channel/coding fields and any Form 2 payloads. Existing filesystem/XA profiles are also tried when a cooked projection loses no nonzero Form 2 data and addressing starts at LBA 0. Mixed modes or nonblank Form 2 payloads prevent that projection. Unclassified frames prevent raw repair; a CUE can separate audio from data.

Failed trials retain the original raw bytes. For a length difference of up to 155 sectors, ISO2BIN can try a shorter or longer data track when CRC32 and MD5 or SHA-1 are available. CUE exports that retain audio keep their original length. Incomplete sectors and ambiguous unframed BIN/audio inputs require correction or a CUE. XA sidecars remain a cooked-input feature.

## ISO-only mode

XA filesystem profiles retain valid empty-file allocation markers. An out-of-range pointer on a zero-length ordinary file is treated as a dummy pointer rather than an allocated sector; the original filesystem bytes are preserved. Nonempty files and directories still require valid extents before an allocation-based profile can run.

When you supply a target, ISO2BIN also checks these XA layouts.

- Easy CD Creator 4 can mark the end of a directory that has one trailing blank sector. ISO2BIN groups directories by allocated size and can adjust one marker in a two-sector directory.
- CD-Bridge volumes can reference files stored entirely on later tracks. ISO2BIN preserves those records and checks for ten blank Form 1 sectors before a blank Form 2 ending, with or without EDC. Directory and path table extents must stay within the track.
- CeQuadrat volumes can retain their XA subheader for 300 blank sectors after the declared volume, followed by two Form 1 or 152 Form 2 sectors. Auto can detect this layout even when the CD-XA marker is absent.

The complete input is treated as one cooked data track.

- **Auto** looks for ISO9660 descriptors and the `CD-XA001` marker. XA-marked images use Mode 2 Form 1; other or ambiguous images use Mode 1.
- Manual Mode 1 and Mode 2 Form 1 choices override Auto.
- Raw sectors receive sync, BCD MSF addressing, EDC, and Reed-Solomon P/Q ECC.
- An optional Redump target can set the filename, authoritative sector count, and expected hashes. Short inputs receive virtual zero-filled cooked sectors; extra cooked sectors are ignored without changing the source.

## Scrambled run-out candidates

For a target mismatch, cooked conversion tests a bounded final-two-sector run-out candidate in the selected data mode. The penultimate payload must be blank. Removing the standard CD scrambler from the final 64 payload bytes must reveal one repeated four-byte word. The declared volume must end no more than 512 sectors before the image ends.

The missing raw suffix is extrapolated from that observed word. Alternatives include a final three-word linear transition toward signed `-256`, independent upper Mode-byte block indicators, zero Mode 2 run-out framing, and unchanged/zero uniform XA submodes or the first three filesystem-derived XA profiles. The two run-out submodes are tried independently (`00`, `08`, `20`, `28`), including zero-body Form 2 framing with or without penultimate-sector EDC. Mode 1 EDC/ECC is recalculated for the first run-out sector. Existing 2048-byte payloads are retained throughout. CRC32 screens candidates; acceptance also requires every supplied MD5/SHA-1 and at least one strong hash. An unexplained suffix remains unmatched. This is a hypothesis checked against the target, not a formatter default or a guarantee that arbitrary run-out bytes can be recovered.

For CD-sized Mode 2 inputs, the run-out candidate may also combine one independent EOR/DATA/EOF flag correction in an earlier Form 1 sector. CRC influences locate candidates without rewriting the image for every sector; collisions retain alternatives. Payloads remain unchanged, EDC/ECC follows the corrected subheader, and every supplied whole-image hash must verify.

After common Mode 2 XA candidates fail, a bounded tail trial also permits one or two completely zero 2352-byte terminal frames. It combines the leading filesystem XA profiles with a preceding blank Form 2 run, submode `20` or `28`, and computed or zero EDC. Up to 512 trailing sectors are examined. Every affected baked payload must already be zero, and size, CRC32 and every supplied strong hash must match before replacing output. A silent raw frame is treated as a target-verified framing hypothesis, not a default for normal data sectors.

Auto still uses the filesystem mode hint. For an unmarked Mode 2 ISO, select Mode 2 explicitly when testing that profile.

## Mixed-mode CUE layout

The CUE is authoritative for per-track source geometry. Supported declarations are:

| Source track | Output behaviour |
| --- | --- |
| `MODE1/2048` | Rebuilt as `MODE1/2352` |
| `MODE2/2048` | Rebuilt as Mode 2 Form 1 |
| `AUDIO` | Copied byte-for-byte, or omitted with Ignore audio |
| `MODE1/2352` | Validated; copied unchanged unless a target-verified repair succeeds |
| `MODE2/2352` | Validated; copied unchanged unless a target-verified repair succeeds |

Single- and multi-file CUEs are supported. The replacement CUE retains indices, pregaps, postgaps and other metadata while updating filenames and cooked track declarations.

An optional single Redump target applies to exactly one data track, not to the concatenated audio/data output. Data-track verification and repairs leave retained audio untouched. Multiple data tracks cannot silently select one target.

**Ignore audio tracks (CUE)** exports data tracks only. Stored audio INDEX 00 pregaps are omitted with their audio tracks; data-track ranges and payloads are retained. The replacement CUE drops audio tracks, renumbers retained tracks and rebases file indices. Raw MSF addresses retain their original disc values, so this data-only export does not represent the original complete disc TOC. Missing audio-only files can be ignored for raw data exports. Cooked data following a missing audio file is rejected because the original disc addressing cannot be established.

CUE checks reject duplicate/unordered track or index numbers, invalid times, empty/out-of-bounds ranges, and detectable raw-versus-cooked declaration errors. Cooked sector addresses account for stored first-track prefixes and declared virtual gaps. Audio files and the source CUE are never rewritten.

## XA metadata

A cooked Mode 2 image normally loses its original XA File Number, Channel Number, Submode and Coding Information. These bytes can be recovered from a DIC `*_EccEdc.txt` log or raw 2352-byte Redumper skeleton. Missing entries use the generic Form 1 subheader `00 00 08 00`. A metadata entry identifying Form 2 is rejected because a 2048-byte source lacks the required 2324-byte payload.

## Validation and safety

- Input and CUE geometry must account for the source bytes exactly.
- Output target hashes are checked when supplied.
- Conversion streams in batches and writes through a `.partial` file.
- A completed BIN can be sent directly to FindCRCs.

When an ISO-only Mode 2 conversion without XA metadata misses a supplied Redump target, ISO2BIN automatically tries common uniform Form 1 submodes (`08`, `00`, `09`, `89`, `88`, `01`, `80`, `81`). It also tests every possible blank Form 2 tail length within the trailing zero-filled cooked sectors, using submodes `20`, `28`, `60`, `68`, `A0`, `A8`, `E0`, and `E8`, with or without EDC. This includes virtual padding added to reach the target size. Nonblank payloads are never converted to blank Form 2 sectors.

CRC-32 screens candidates without repeatedly rewriting the image. A candidate is accepted only when every supplied hash matches, including MD5 and SHA-1 when present. The activity log records the winning submode, tail length, and EDC setting. If no candidate matches, the standard conversion is retained for the normal target validation/reporting. CUE data-target repairs can reuse these profiles under the raw-source projection restrictions above; supplied XA metadata suppresses profile searches.

If the common patterns fail, a last-resort pass tests all 128 Form 1 submode byte values (Form 2 bit clear) against all 128 Form 2 submode byte values (Form 2 bit set), every blank tail length, and both Form 2 EDC settings. This exhausts uniform submode-and-tail combinations.

The target fallback also tries filesystem-derived sector-specific profiles before the exhaustive uniform pass. The older Easy CD Creator profile uses `89` file/directory end markers and path-table endings. The Roxio 5 profile uses `88` file endings, `09` descriptors, `08` path tables, and `89` markers on the first and primary-sized final sector of multi-sector directories. Corresponding primary/Joliet directories are matched by file extents and tree structure so different names and Joliet sizes are handled. Application IDs order the hypotheses; blank or different IDs do not exclude Roxio profiles. Supplied XA metadata remains authoritative.

The PrimoSDK reference profile uses an `08` system area, `09` metadata endings, and `89` file endings. Its post-volume layout has one `08` Form 1 sector followed by zero-submode Form 1 sectors. This reproduces the observed PRIMOSDK 1.0.281 reference; it is still a hypothesis for other discs.

When preferred profiles fail, ISO2BIN crosses the supported policy choices: system and gap submode `00`/`08`; file endings `89`/`88`/`08`/`09`; ten directory marker policies (including primary-sized and allocated-sized Joliet markers and all-sector EOF markers); five path-table policies (including `89` on every table sector); and descriptor submodes `09`/`08`/`89`. Descriptor terminator EOF is tried separately from the other descriptors. Identical maps are deduplicated and generated one at a time.

Additional generic candidates cover EOF only on partial-sector files; first/last occupied directory sectors; the final allocated directory sector of each descriptor namespace; and a closing marker on a single blank allocated directory page. These are alternatives checked against the target, not unconditional mastering rules. Other maps cover plain metadata with `88` file ends, `01`/`81` EOR/EOF metadata, and `09` directory bodies with `89` endings. Application names and disc titles do not select or exclude these candidates.

Buffered-directory alternatives omit EOF when the final directory record leaves less space than either a minimum 34-byte record or the final record's own size. A separate legacy/Roxio alternative keeps `08` throughout the post-volume region while preserving its payload, including nonblank sectors. Zero-length files can optionally reserve a sector marked `89` or `88`; only in-track addresses beyond the system area that are unclaimed by nonempty files, directories, path tables or descriptors are eligible. These remain independent target-tested hypotheses.

Small-file alternatives omit EOF on sector-aligned files up to a bounded threshold (8, 16, 32, 64 or 128 KiB), while retaining EOF on larger or partial-sector files. These are candidate policies rather than an assertion about the writer's buffer implementation. Further combinations put `89` on blank, unclaimed gaps inside the metadata allocation region; nonblank gap payloads disable that alternative for the affected range.

For hybrid images, an Apple partition map and a coherent classic HFS master directory block can establish a separate partition stream. An optional profile keeps that complete partition window at `08`, overriding ISO file-end markers inside it while preserving every payload byte. Partition bounds and allocation geometry must fit the track; an HFS label alone is insufficient. This models the observed partition stream rather than guessing individual resource-fork endings. These HFS and metadata-gap alternatives also combine with the supported generic file policies and tail layouts.

If all first sixteen cooked sectors are zero, a blank Form 2 system-area profile is also available. Its EDC is computed independently of any zero-EDC suffix. Nonzero source system data disables this profile. Each map is combined with every blank suffix length, every Form 1/Form 2 submode and both suffix Form 2 EDC settings. Split-tail candidates use both the post-volume range and the complete verified blank trailing range, where different. They test every two-run split using `00`, `08`, `09`, `88`, `89`, `20` and `28`, plus independently chosen first/middle/closing headers with a one- or two-sector closing run. Uniform `00` and `08` Form 1 bases also participate. All Form 2 replacements require blank cooked payloads.

The single-byte pass can coexist with a blank Form 2 system profile when the edited sector is Form 1. Joint searches also combine a correction with the existing uniform-suffix, common two-run and short three-part blank-tail families. DATA/EOR/EOF corrections near parsed extent and tail boundaries are indexed first. A final fallback tries every one-byte File Number, Channel Number, Coding Information or Form 1 Submode XOR at every Form 1 sector outside the tail overlay. It holds at most 65,536 tail plans per batch, preserving the full candidate space while bounding memory. This final pass can be expensive and remains cancellable.

The split-tail search also mirrors its short boundary runs: a uniform leading region, a one- or two-sector island, then an independently chosen final sector. This covers blank Form 1/Form 2/Form 1 endings without requiring an arbitrary three-run search over every pair of split positions. Form 2 EDC choices remain independent per run.

Expanded tail combinations use the end of all declared file/directory/path-table extents, the volume boundary and the verified blank suffix as anchors. They include general two- and three-run layouts with the common submodes above. Indexed CRC split contributions screen three-run layouts without rebuilding every split. Computed and zero EDC are separate variants even when adjacent Form 2 runs share the same submode. Four-run alternatives use 150/300-sector Form 2 blocks and a two-sector Form 1 separator, with an optional small gap between the final extent and volume boundary.

Form 1 tail runs preserve nonblank source payloads. Additional candidates use `00` on zero cooked sectors and `08` on nonzero sectors, optional leading DATA runs and EOF/EOR markers at the last nonzero or final Form 1 sector. A blank Form 2 suffix can be combined with these candidates; every Form 2 range is checked against the source blankness map.

Periodic alternatives solve a repeating `00`/`08` DATA-bit mask using grouped CRC contributions. Periods 2–32 are considered in 150-sector, 152-sector or remaining-tail windows, anchored at the volume boundary, its 150/152-sector offsets or up to 32 sectors after the final declared extent. Leading/trailing Form 1 runs and a blank Form 2 suffix remain independent. At least two cycles must fit, and solutions with more than four unconstrained CRC bits are skipped. For periods above 16, at most four phases may differ from the majority DATA setting. Masks are solved from the target CRC rather than selected by disc names, stored image hashes or hard-coded observed patterns. Every surviving candidate still requires all supplied hashes.

The last-resort sector-specific pass tries every possible single-byte change to File Number, Channel Number or Coding Information, and every Form 1 Submode change, at every sector against the filesystem maps. For the three preferred maps, it also solves independent EOF/EOR choices at individual file ends and EOR choices at metadata record ends, combined with every common tail split. This independent search is limited to 26 flag bits. The preferred Primo map additionally tries independent metadata EOF bits with canonical tails, up to 36 bits. Cases leaving more than four unconstrained CRC bits are skipped and logged. These limits keep the search finite; arbitrary independent four-byte headers on every sector cannot be exhaustively enumerated. CRC survivors must match all supplied strong hashes. Failure retains the standard conversion and is not evidence that the ISO's payload differs.

Mode 1 target verification also tests observed nonzero reserved-byte patterns derived from the CD scrambler mask: uniform or alternating 98-sector blocks, with either phase and optional two canonical final sectors. Standard Mode 1 is tested first. Trial promotion requires the correct size, CRC32 and every supplied MD5/SHA-1, including at least one strong hash. These bytes cannot be recovered directly from the baked 2048-byte ISO and no disc-name selector is used.

## Additional Mode 1 raw framing candidates

For an unmatched target with a strong hash, ISO2BIN can test bounded repeated fill runs whose baked payloads are all zero, all 55 or the CD-scrambled form of all 55. The complete body follows that fill recipe; a shared three-byte MSF field is solved using CRC32, with a bounded nullspace. Terminal upper Mode-byte flags can also be recovered while recomputing Mode 1 EDC/ECC. Size and every supplied target hash must match before a candidate replaces the ordinary conversion. No file payload is inferred or changed.

Repeated Mode 1 fill-run recovery also permits one canonical closing sector. Ordinary zero-fill searches are limited to ten- or eleven-sector maximal runs; other supported fills remain bounded. CRC32 only selects candidates: size and every supplied target hash must match before output promotion.

Later-session XA and blank-frame candidates:

A Mode 2 track may retain absolute filesystem addresses from a later session. ISO2BIN can derive a positive address base when a bounded scan finds a unique root self-record corroborated by the declared Type-L root path-table entry. It translates pointers for profile analysis only; it preserves the original payloads and metadata bytes. Supported Form 1 XA profiles can combine with an independently sized blank, zero-submode suffix. Only a candidate matching size and every supplied target hash replaces the ordinary output.

For Mode 1, zero cooked payloads may correspond to completely blank raw frames. A bounded CRC screen can select a subset of candidate positions in the system area and near volume/track boundaries. This is not a search through arbitrary zero-filled file sectors. Full target hashes are mandatory.

### Optional DIC logs

Native raw-source repair now shares its implementation with DIC donor scanning. Both can combine payload and exact-sector captures with supported Mode 1 XA metadata cleanup, hidden-payload reconstruction, logged raw faults and trailing replay.

When the native map contains Form 2 sectors, a cooked ISO cannot establish the missing 276 payload bytes. Log-aware ISO2BIN first tests zero extension with the logged XA and EDC policy, then retains the existing target-verified profile fallback. Blank Form 2 layouts, including either EDC policy, are accepted only when size and every supplied target hash match. The XA Form bit determines the form, including native lines saying `mode 2 no edc` without a form number. Nonzero missing payload is not inferred from the map.

Native framing recovery combines exact MSF bytes, raw Mode flags, both XA copies, Mode 1 reserved bytes, logged zero frames and supported checksum faults on one temporary candidate. Mixed-mode maps use a payload-preserving initial projection before testing the logged per-sector formats. Complete sector-only maps may be imported for this source repair path when their physical count agrees with the raw DAT length; file-based DIC reconstruction remains disabled without file records.

At logged faults, bounded candidates include Mode 2 Form 1 parity calculated with the header included, terminal CD-scrambling transitions, and the established interpolation/hold run-out model. With a complete source, a run-out candidate must preserve every supplied payload byte. File-only rebuilding retains its stricter allocation guards. Retained logged framing can be combined with run-out recovery without searching unrelated XA profiles. Size and every supplied CRC32, MD5 and SHA-1 remain mandatory; failure leaves the original conversion unverified.

Two further error-recreation profiles use the complete cooked source:

- A contiguous suffix with unclassified native headers may contain shifted, scrambled blank Mode 1 sectors. An embedded sync/header inside the supplied 2048-byte window establishes the sample shift and addresses. Each source window and logged MSF must agree with the proposed framing. Closing Mode 0 headers are read from that same source evidence. A preceding logged Mode 1 fault can combine with a checksum-only transition while retaining its entire supplied payload, including nonzero file data.
- Two logged Mode 2 block-indicator tail sectors may retain a zero-hold CD-scrambling pattern in the supplied payload. A bounded terminal stereo template treats a small set of partial right-channel sample bytes as erasures. CRC32 screens candidates; size, MD5, SHA-1 and any other supplied target requirements still decide acceptance. At most eight CRC survivors receive complete hash checks in this stage. Captures and source payloads remain protected.

Choose a native DIC log folder to first test logged captures and raw/C2 error recovery. If needed, ISO2BIN also calls the shared DIC source-file rebuilding pipeline, including packed Joliet allocation and trailing-sector replay. Ordinary files are extracted from the complete original ISO/BIN, rather than a track-length conversion which may have trimmed source data. The extraction manifest is excluded: filename tables are reconstructed from logs and visible source names, rather than copied from source-image metadata. Every supplied size/CRC32/MD5/SHA-1 must match before a repair is accepted. If all candidates fail, ISO2BIN keeps its ordinary conversion. For CUE input this applies to one data track; select Ignore audio tracks when necessary.
