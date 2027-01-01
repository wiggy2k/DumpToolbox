# Changelog

## Unreleased

## 0.9.012 — 2027-01-01

### FindCRCs

- Recover mixed-mode Track 02 pregaps containing scrambled or unscrambled Mode 0 sectors with zeroed or disc MSF addresses. FindCRCs uses the matched start of Track 03 to align the audio independently of the data track.
- Automatic recovery checks every encoding combination across the first 12 eligible sectors, plus longer repeating layouts and runs with a single encoding change. Use the optional **Mode 0 layout** field to specify any sequence within the file-backed pregap.
- Mode 0 recovery preserves other audio and data. It requires CRC32 and at least one of MD5 or SHA-1, and verifies every supplied hash before saving the recovered track.

### ISO2BIN

- Added Easy CD Creator 4 recovery for directory end markers that depend on directory size and padding.
- Added CD-Bridge recovery for volumes that reference whole files on later tracks. ISO2BIN checks both generated and zero EDC for the blank Form 2 ending.
- Added CeQuadrat XA recovery for extended post-volume headers and two supported track endings. Auto can identify these layouts even when the CD-XA marker is absent.

## 0.9.011 — 2027-01-01

### SkeleTool

- Fixed a loading error when a Redumper skeleton contains Mode 2 Form 2 sectors in the first 16 sectors. SkeleTool now handles any ordering of Form 1 and Form 2 sectors, including entirely Form 2 system areas.
- Match and verify `SYSTEM_AREA` and `SYSTEM_AREA.XA` independently. Supply non-zero XA payloads from a raw image or a separate file. SkeleTool can regenerate a zero-filled stream when its length and SHA-1 match the manifest.
- Restoration preserves the original sector order and XA subheaders, rebuilds error-detection and correction fields, and checks for changes to matched payloads and sector forms before accepting the output.

## 0.9.010 — 2026-12-31

### Disc conversion

- **CDI2BIN** now omits the first track’s stored pregap in both standard and Redumper-style output. CUE indices and optional SUB data stay aligned. Later pregaps and audio are preserved.
- **CDI2BIN** adds optional Redumper-style handling for Mode 1 and Mode 2 Form 1 sectors with invalid stored EDC. Choose a `00` or `55` body after the regenerated sector header. The default is `55`. Standard conversion preserves raw bytes. Form 2 sectors and ECC-only faults remain unchanged.
- **NRG2BIN** removes the first data-track pregap by default. Turn off **Remove first data-track pregap if present** to retain it. Audio-first pregaps and later track and session gaps remain intact.
- **ISO2BIN** accepts Redump URLs and disc IDs, restores exact volume descriptor dates and can correct data-track lengths by up to 155 sectors while keeping audio boundaries intact.
- **ISO2BIN** detects and validates raw BINs, reports framing and error-correction problems, and can recover terminal sectors, scrambled runout and recorder identity data. Without a target it copies raw bytes unchanged.
- Mode 2 conversion can retry XA submodes, file and metadata flags, blank Form 2 tails, split post-volume layouts and individual XA fields. Filesystem-based profiles cover Easy CD Creator, Roxio and PrimoSDK. Explicit XA metadata takes priority. Failed trials retain the standard conversion.

### DIC and log-aware ISO2BIN recovery

- Combine logged sector captures, raw framing, donor images and ordinary source files. Recover hidden protection data from suitable images and restore cleared XA records when supported by the logs. Replacements must match the target size and every supplied hash.
- Rebuild missing primary directory branches from a complete Joliet tree. Preserve logged primary path-table numbering, physical directory placement, exact sector boundaries, directory lengths, timestamps, hidden flags and record padding.
- The saved **Try all Joliet variations** option retries complete rebuilds after a hash mismatch. Retries cover primary ISO names, case and stem ordering, independent record and path-table sorting, version suffixes, trailing dots and alternative directory layouts. Profile selection, duplicate elimination and CRC screening reduce repeated work.
- Improve handling of duplicate short names, Windows NT 8.3 checksum aliases, numeric and hexadecimal ordinals, punctuation, spaces and files stored in larger allocations. Resolve ambiguous assignments together with layout and naming choices when the source evidence supports them.
- Expand formatter support for CeQuadrat/WinOnCD directory links and padding, Easy CD Creator and IMAPI ordering, Roxio path-table padding, RecordNow DX/MAX aliases, Primo/Prassi prefixes, Padus CP932 ordering and APLIX CDWRITER ordering and empty-filesystem initialization.
- Recover Nero file mappings from NRI project data and verify alternative private CRC values against the original hashes. Support GEAR directory snapshots, Meridian CD Publisher headers and buffered sectors, Personal Scribe signatures and Rock Ridge continuation records.
- Replay complete raw error captures, including opaque end-of-track frames. Improve C2 alignment, XA file-number recovery and repair of adjacent Q-parity bytes in logged faulty Form 1 sectors. Protect already correct captured sectors during retries.
- Recover numbered and periodic fills, stale post-volume sectors, runout and file-end slack. Additional buffer rules cover Easy CD Creator, CD-Producer and OMI QuickTOPiX. Recovery can combine slack with directory and runout repairs.

### Source matching, SkeleTool and catalogues

- Preserve distinct empty and associated files even when names or extents coincide. Match classic Mac resource forks by validated structure, size and timestamps. Improve matching for relocated Rock Ridge trees, incomplete logged paths and enhanced-CD absolute extents.
- Escape Windows device names, invalid characters, trailing dots and spaces, and file/directory name collisions reversibly during extraction. Split images can supply available files even when other payloads fall outside the selected track.
- **SkeleTool** can use 7-Zip to recover missing files from installer cabinets and restore file-end slack from matching source images. It preserves manifest-confirmed Redumper error framing in mixed gaps and warns when a filesystem extends beyond its skeleton.
- **SHA-1 catalogues** read High Sierra filesystems in cooked and raw images. Scans can use a data track’s INDEX 00 when INDEX 01 lacks a valid descriptor. A failed UDF fallback preserves the original ISO error so other readers can try the image.

### FindCRCs and maintenance

- **FindCRCs** can replace damaged bytes at the beginning of the first audio track or end of the last track with silence without changing track length. The search checks every byte boundary and requires a strong hash.
- Removed duplicate CDI, MDF and NRG inspections and repeated progress messages. Shared Joliet parsing, name projection, fill recovery, file-end slack and hash checks across recovery paths.
- Updated the user guides and corrected version reporting in the title bar, About dialog, saved settings and Redump requests.

## 0.8.113 — 2026-10-06

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- DIC recovery can resolve bounded ambiguous source-file assignments before resurrection using proven parent directories, compatible names and exact sizes. Independent metadata/payload CRC deltas screen the assignment combinations; only an original CRC32 plus MD5/SHA-1 match commits the recovered identities. Unverified assignments remain unresolved.
- SkeleTool recognizes Toast 2.5 through 9.0.5 classic-HFS partition-map variants and can reconstruct a missing primary HFS master directory block from a surviving alternate copy. All generated GAP and system-area payloads must match their manifest SHA-1.
- SkeleTool identifies the observed 152-sector zero post-HFS tail when both its geometry and manifest hash agree.
- DIC recovery shares SkeleTool's Toast classic-HFS partition-map variants, tests a missing primary MDB against a fully logged surviving alternate, and recognizes the exact 152-sector post-HFS tail geometry. Logged bytes and occupied extents remain protected; original CRC32 and all available MD5/SHA-1 hashes must verify before any candidate replaces the rebuild.
- DIC same-disc source matching accepts valid blank ISO volume labels when both labels agree and the complete primary volume descriptor matches. Conflicting labels or descriptors still prevent metadata donation.
- DIC rescans literal filenames and exact sizes inside mutually proven parent directories and unchanged child-directory chains, rejecting conflicting source claims and ambiguous collisions. This supplies trustworthy Joliet identities without requiring unique file sizes or timestamps.
- CeQuadrat bridge recovery supports validated Mode 2 Form 1 sectors and their supplementary path-table numbering. Ambiguous source searches can test bounded nonstandard root alignment padding together with naming/footer candidates; every original hash must match before padding or source identities are accepted.
- Ambiguous DIC source searches cache independent formatter/footer CRC deltas across Joliet assignments, retaining overlap protection and full original-hash verification.
- Source-image scans try up to 152 zero-filled tail sectors when a GAP extends beyond donor ISO/BIN EOF. The full manifest SHA-1 verifies the donor payload and appended zeros, which are streamed during restoration.

### Changed

- NRG2BIN offers a default-on “Remove first data-track pregap if present” checkbox. Analysis and conversion use the same setting, omit only the stored first data-track pregap when enabled, and recalculate output offsets and CUE indices.
- DIC detects applicable CeQuadrat/WinOnCD footer layouts before starting Joliet variations and checks the current layout first. Naming and source-ambiguity searches screen combined Joliet/footer CRC changes, with full hash verification required before promotion; occupied or authoritative sectors remain protected.
- DIC recognizes proven Nero collision aliases as Joliet name evidence and restores identical candidate payloads without inventing a long-name identity. Leading-dot Level-1 filenames are supported, larger video ambiguities can be searched, and single-directory ambiguities test source assignments together with every distinct supported Joliet naming combination.
- After a complete DIC rebuild fails its expected hashes, an optional Joliet search tests all 3,456 supported combinations of record ordering, path-table ordering, name shortening, version suffixes, space handling, supplementary root XA numbering, sector terminators, depth-first directory placement and root parent-record lengths. Candidates are isolated and cancellable; only a match against every available expected hash replaces the rebuilt BIN.
- Joliet searches reuse the initial whole-image CRC32 and predict candidate CRCs from changed metadata sectors, including raw framing and EDC/ECC. Only CRC matches are copied and fully hashed; recoveries without an expected CRC32 retain full candidate verification.
- DIC uses separate Have/Need directory trees with live counts, matching the SkeleTool layout. Hidden Nero NRI payloads appear as required special files and must be matched or fully preserved in the logs before a complete rebuild; matched payloads are restored at their original extents before the existing Nero system-area recovery.
- Source-image match logs explicitly report appended zero tail sectors, their byte count, and verification of the complete padded payload.
- Toast HFS structures erased by a GAP appear as separate HFS-only evidence in the matched and still-needed trees, preserving the ordinary ISO filenames and sizes. Evidence moves to matched when its containing GAP is recovered, and its unresolved warning is cleared.

### Fixed

- DIC reconstructs supplementary directories immediately before their primary counterparts when the logged SVD proves root adjacency and all mapped directory ranges fit safely. Internal dot and parent-link flags are preserved independently from logged primary records. Joliet retries include little-endian UCS-2 byte ordering without changing stored names.
- DIC numeric alias ordering can use independent size/timestamp or hash anchors across several directories of the same file type. Consumed-source fallback guesses cannot anchor that ordering. Closed literal/tilde filename pairs can repair swapped projections; checksum and hexadecimal-ordinal matchers require their actual special-name patterns.
- EOF slack rules support hash-tested shifted cached-sector offsets, including initialized XA prefixes. Easy CD Creator 5.1 (104) CD-BRIDGE and 5.0 (310) blank-System-ID observations are included. DIC ambiguity and Joliet searches can combine matching file-tail recipes with metadata before verifying every original whole-image hash.
- DIC alias-family ranking excludes independently proven literal siblings that do not consume alias numbers. Complete numbered literal families can match inside mixed-name directories while extra competing long names remain unresolved. Small hash-verified source ambiguity searches now include the shared XA-number and supplementary root-identifier conventions used by ordinary Joliet retries.
- Hash-verified Joliet retries support the two-byte zero root identifier used by some supplementary path tables, alongside the usual one-byte identifier plus padding. All declared table copies are checked; filenames and table geometry remain unchanged, and logged evidence takes priority.
- DIC retains the volume number proven by the supplementary descriptor, including zero. Hash-verified Joliet retries test a shared XA file number across the generated tree with eight CRC basis changes instead of multiplying the naming search by 256.
- Mixed-mode discs with multiple data tracks select the unique track containing the logged filesystem path-table and payload extents. Repeated identical primary path-table listings are collapsed only when the declared table length proves complete duplicate copies.
- DIC hash-verified ambiguity recovery revisits short-name simulator assignments when a same-size literal sibling competes with the inferred name. Logged protected-file ranges beyond logical file length now explain why complete file matching can still leave unlogged protection data missing.
- DIC matches renamed Nero project payloads by signature and unique length, and validates complete separator-compacted collision families against consistent directory anchors, sizes and timestamps. Competing literal palette names remain eligible for full-hash ambiguity resolution instead of being claimed by a speculative extent/name bracket.
- Joliet synthesis preserves Apple AA Finder records alongside XA attributes, converts logged nested Nero project records to supplementary identifiers, and uses surviving primary descriptors for mastering-profile selection. Formatter recovery tests line-feed variants; bounded root-XA and evidence-proven numbered-fill candidates require every original whole-image hash before replacement.

- DIC accepts prefix-plus-hexadecimal-ordinal aliases as Joliet identities only after validating the complete source path against actual sibling ordering, including directories and leading-dot files. Earlier size-based matches and older saved progress are revalidated instead of losing long-name evidence; wrong counters remain untrusted.

- DIC reconstructs empty Joliet directories without inheriting nonsemantic primary zero padding. Unique zero-byte names in proven source parents are retained as identity-only matches, and Windows-trimmed trailing-dot retries run even when every payload is already matched; restored zero-byte spellings do not create duplicate aliases.
- Hash-verified Joliet retries can test contiguous depth-first placement instead of a superficially safe fixed translation. Filesystem areas located after file payloads use the next occupied extent and declared path tables as their allocation bounds.

- DIC Joliet reconstruction accepts complete, size-verified Level-1 collision ranks as long-name evidence. Naming retries cover formatters that reserve directory-sector terminators, allocate directory bodies depth first independently of path-table numbering, or retain the primary root length in the supplementary root parent record.
- DIC ambiguity recovery combines repeatable formatter system-area templates with payload assignments and Joliet/footer candidates. Personal Scribe 1.2a is supported as a shared formatter signature; every original whole-image hash must verify before a candidate is accepted.

- DIC numeric-alias matching handles multi-digit suffixes, shrinking stems and shared-prefix collision counters. Complete one-to-one families must fit every size and agree with at least three established directory matches; conflicting anchors reject the proposed ordering. Unicode compatibility filename-ordering candidates preserve the original names and require full-image hash verification.
- Mixed-mode and enhanced-CD DIC recovery selects the data track from CUE/disc evidence and uses its DAT length and hashes. Only that physical track range is synthesized, preserving absolute framing for data-last layouts. Matching track records in mainInfo supply the fallback when DAT/CUE are unavailable; ambiguous records and whole-disc hashes are not substituted for track-only hashes.

- DIC ambiguity recovery no longer requires a Joliet tree on a proven ISO9660-only disc. A complete PVD-to-terminator descriptor sequence must establish that no supplementary descriptor exists; unknown or incomplete descriptor evidence retains the conservative behavior. Payload assignments still require all original whole-image hashes and leave filesystem sectors unchanged.

- After a complete DIC rebuild fails its hashes, recovery tests the existing repeatable RomMaker system-area templates at every possible start sector. Exact logged sectors, occupied extents and nonzero data are protected; CRC32 screens candidates and MD5/SHA-1 must confirm the complete image before replacement. This reuses formatter templates without disc titles, paths, sizes or hash exceptions.

- Files-only DIC extraction retains empty visible folders and recording timestamps. Generic matching supports accented short-name aliases, streams comparisons of large equivalent payloads, and learns case-sensitive numeric alias ranks only from consistent existing sibling matches. Competing literal names are revisited through full-image hash verification, and logged Joliet path-table lengths constrain Windows-trimmed directory names.
- Joliet synthesis preserves semantic XA tails behind primary-record zero padding while omitting the namespace-specific padding. Bounded source-assignment searches combine multiple directory choices with naming variations and supplementary-root XA conventions; original whole-image hashes remain mandatory before accepting speculative identities.

- DIC ambiguity searches also verify alternatives for trailing dots removed from source filenames and trailing spaces removed from truncated 64-character directory names by Windows extraction. Verified original spellings are saved alongside the unchanged physical source paths for later rebuilds.
- DIC preserves legacy single-byte primary identifiers, exact matched parent-directory identities, trailing Joliet spaces and extended file-name lengths. Easy CD Creator supplementary root links use their namespace XA file number, and retained source folders supply empty-directory names without copying donor filesystem sectors.
- DIC import can recover files from a complete Joliet directory tree captured in `mainInfo` when no primary ISO9660 file records exist, preserving the original empty primary root and exact Unicode filenames. Older logs now correctly end drive-offset capture parsing at named section headings so subsequent filesystem metadata is retained.
- Redumper hash paths with a literal `/0/` root prefix now map to the ISO root while preserving exact matches for real directories named `0` and original manifest paths in reports.
- Redumper `GAP_#######` addresses now resolve relative to a split track's raw-header base LBA, with bounds checks to prevent gaps from extending beyond the track.

## 0.8.112 — 2026-09-29

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- Added Sub2TXT to Other Tools for decoding DiscImageCreator/CloneCD `.sub` and Redumper `.subcode`/`.subchannel` files. Conversion runs in the background, pages large results, can jump directly to LBA 0, summarizes CRC-valid MCN and per-track ISRC values, and saves the complete readable output.
- SkeleTool can now reconstruct Redumper's repeatable zero/`0x55` `GAP_*` layout. Candidates follow Redumper's sector hashing rules and are accepted only when every available manifest SHA-1 matches.
- SkeleTool now uses companion `.sub`, `.subcode`, and `.subchannel` evidence—including Zstandard-compressed files—to report track/index boundaries and other subchannel evidence around missing GAP regions.

### Changed

- Source-image scans now log explicit GAP and `SYSTEM_AREA` match decisions, distinguishing direct region matches from the source-derived Toast 2.5 `MRKS` marker variant.

### Fixed

- SkeleTool source-image matching now recognizes the Toast 2.5 Apple partition-map `MRKS` reserved-tail variant. It adds or removes only the marker and accepts the generated `SYSTEM_AREA` only when its full manifest SHA-1 matches.
- SkeleTool now assigns the canonical empty-stream SHA-1 to ordinary zero-length skeleton files omitted from the `.hash` manifest, treating them as satisfied instead of reporting a missing hash/source payload.

## 0.8.111 — 2026-09-27

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- After a complete DIC rebuild misses its original whole-image hashes, Joliet recovery now tests every other supported directory-record ordering in temporary candidates—case-sensitive, case-insensitive, primary-record order, and accent-folded case-sensitive—and promotes only a candidate that matches every available target hash.

## 0.8.110 — 2026-09-26

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- SkeleTool can save a text fix report with separate `HAVE` and `MISS` lists, using each entry's SHA-1 and original pathname from the Redumper `.hash` manifest. XA matches report the exact `.XA` hash/path variant, while skeleton files absent from the manifest are identified explicitly.

### Changed

- SkeleTool now separates matched/ready entries from still-needed/unknown entries in two independently scrollable trees. Each view preserves the ISO directory hierarchy, shows descriptive colour-coded statuses and summary counts, and is rebuilt after source or catalogue matching.
- SkeleTool now solves Nero's four private `SYSTEM_AREA` bytes directly from a matching Redumper whole-image CRC32 after restoring the other payloads, including each candidate's raw-sector EDC/ECC effects. The derived value is accepted only when the generated 32 KiB `SYSTEM_AREA` matches the manifest SHA-1; the vectorized SHA-1 search remains available as an automatic fallback.

### Fixed

- SkeleTool now hashes source ISO/BIN file extents incrementally and exposes matched image extents through a seekable stream during resurrection. Direct image matching and restoration therefore support files larger than 2 GiB without allocating the complete file in memory.

## 0.8.109 — 2026-09-20

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- SkeleTool can now rebuild known repeatable `SYSTEM_AREA` layouts, including Personal RomMaker variants, `Dummy Apple Volume` Apple partition maps, and the repeated all-`FF` HFS bitmap layout. Generated 32 KiB payloads are accepted only after matching the manifest SHA-1.

### Fixed

- SkeleTool now preserves non-ASCII primary ISO9660 identifier bytes when reading both skeletons and Redumper hash manifests, preventing accented filenames from appearing as unmatched `?`/`�` pairs.
- SkeleTool source-image scans now hash fixed `SYSTEM_AREA` and `GAP_*` logical regions as well as ISO files, allowing an alternate ISO/BIN with matching special-region SHA-1 values to satisfy those resurrection entries.

## 0.8.108 — 2026-09-20

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- SkeleTool now detects Nero's hidden `!!MSxxxx.NRI`/`NeroISO` project data and reconstructs the missing 32-byte sector-15 `SYSTEM_AREA` record, recovering its four private bytes with a cancellable, vectorized SHA-1 search and dedicated progress window.
- DIC recovery now detects the same embedded hidden-NRI directory record in exact `mainInfo` directory sectors. It uses directly captured private bytes when available; otherwise, after a complete rebuild, it solves them from the whole-image CRC32 and retains the generated system area only when the DIC MD5/SHA-1 also verifies.
- ISO Extractor now detects and extracts Nero's embedded hidden NRI project payloads, recording their `NeroISO` signature, LBA, length, SHA-1, and matching sector-15 private value in the extraction manifest.
- SkeleTool source-image, source-folder, and SHA-1 catalogue scans now recognise hidden or standalone NRI payloads; existing ISO9660 catalogue entries are scheduled for a one-time refresh.
- SkeleTool, ISO Extractor, source-image scans and catalogue scans now warn when a parsed hidden NRI directory record or structurally valid Nero sector-15 record references a missing/invalid `NeroISO` payload. Arbitrary non-zero system areas do not trigger this warning.
- SkeleTool now accepts historical raw-LZMA skeletons, Zstandard-compressed skeletons, and `.skeleton` entries stored in 7z/ZIP/RAR/gzip/bzip2/XZ/TAR archives, expanding them beside the selected input with load progress.

### Changed

- Compressed skeleton working copies use predictable neighbouring filenames: an already-named `name.skeleton` expands to `name.skeleton.temp`, while `name.skeleton.zst`/`.zstd` expands to `name.skeleton`; existing files are never overwritten.
- SkeleTool and DIC file trees now show yellow folder icons and sort folders together before a contiguous file list at every level.

## 0.8.107 — 2026-09-13

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- Disc-evidence-backed EOF rules now distinguish directly proven residue from `HashTrial` candidates, add FinalBuilder's 32-sector mode, correct Easy CD Creator 5.3 (010), disable the disproven QuickTopix 2.20 rule, and retain uncertain Easy CD/Roxio/CD-Producer observations only for whole-image hash trials.
- Joliet naming profiles can now select `;1` versus unversioned file identifiers, directory-record ordering, path-table ordering, opaque `~x` aliases, and `_hhhh` hexadecimal ordinal aliases for the mastering families that exhibit them.
- DIC now offers an opt-in **Force matched Joliet names** mode that accepts saved source-relative pathnames without ISO9660 projection/collision revalidation while retaining payload, size, extent, and donor checks.
- Disc Evidence now records UDF anchors, main and reserve descriptor sequences, partition maps, descriptor tag checksum/CRC status, required-zero violations, exact raw structure bytes and fingerprints, and complete current/previous Virtual Allocation Table generations in dedicated database tables and CSV exports.
- UDF VAT loading now supports immediate tables and recorded short, long, or extended allocation descriptors, including tables split across non-contiguous extents.

### Fixed

- UDF VAT discovery now reads the ICB File Type from its correct byte, accepts the UDF 2.x type 248 and confirmed UDF 1.50 form, searches the complete recorded partition, and can fall back to alternate anchors or the reserve volume descriptor sequence.
- Disc Evidence no longer classifies every UDF filesystem as DVD; CD-sized UDF images remain CDs.

## 0.8.106 — 2026-09-09

### Fixed

- Simplified the DIC associated-file prompt so it states the required ISO Extractor workflow without overwhelming implementation details.

## 0.8.105 — 2026-09-09

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- ISO Extractor now recognises UDF-only cooked ISO and raw BIN/IMG images, including write-once virtual partitions backed by a Virtual Allocation Table, and records UDF source paths in its DIC-compatible manifest.
- SkeleTool can hash and restore logical files directly from UDF-only source images, and the SHA-1 catalogue can index and later materialize UDF files.
- DIC donor scans can use UDF-only images as conservative pathname-and-size file-payload sources without treating UDF metadata as ISO9660, Joliet, or raw-sector evidence.
- DIC can test exact donor footer sectors and all known deterministic CeQuadrat/WinOnCD end-of-volume footer layouts after a complete rebuild, promoting a candidate only when every available target hash matches.
- Disc Evidence now validates CeQuadrat text and binary footer structure, self-LBA fields, checksums and zero-filled tails before classifying exact footer evidence.

### Fixed

- Joliet donor matching now recognises Nero's numbered Level-1 collision aliases while requiring compatible parent paths and filename shapes.
- WinOnCD preparer identities are consistently recognised as CeQuadrat-family mastering evidence.

## 0.8.104 — 2026-09-06

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- Disc Evidence now records ISO9660 and Joliet identifier-padding bytes, System Use data, raw directory-record fingerprints, out-of-volume records, metadata/file overlaps, and non-zero system-area, unclaimed, descriptor and post-volume regions.
- Analysis exports now include complete filesystem-record observations and classified mastering-region observations, including duplicate locations for matching post-volume sectors.
- DIC can retain non-zero Joliet identifier-padding evidence from a donor, build a temporary candidate after a complete recovery, and promote it only when the original whole-image hashes verify it.

### Fixed

- CeQuadrat/WinOnCD Joliet directory bridges can now span the full reserved range before the primary Type-L path table instead of being limited to one sector.
- CeQuadrat footer metadata is no longer guessed from the formatter signature alone; exact logged or same-disc donor evidence is preserved, while unsupported footer layouts remain unsynthesized.
- Disc detection accepts both the standard `CeQuadrat` spelling and the observed legacy `CeQudrat` spelling.

## 0.8.103 — 2026-09-06

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- Disc Evidence exports now retain decoded and raw ISO9660/Joliet recording timestamps and report name-mapping candidate counts both before and after timestamp filtering.
- The Disc Evidence database migrates existing catalogues for the new timestamp and candidate-count fields and queues stale evidence for refresh.

### Fixed

- DIC Joliet recovery now accepts primary ISO9660 filenames ending in a trailing period when the mapped Joliet filename omits the empty extension, and recognises exact donor matches carrying mapped Joliet provenance as trustworthy naming evidence.
- DIC donor-image matching no longer rejects an otherwise exact payload solely because the ISO9660 hidden/existence flag differs between masterings; structural file flags remain strict.

## 0.8.102 — 2026-09-04

### Fixed

- NRG-to-BIN conversion now reconstructs Nero DAO mixed-mode Track 2's three-second pregap as 75 scrambled data sectors followed by 150 stored audio sectors, while omitting the duplicated first-track lead-in.
- SkeleTool now checks both directions between the skeleton's ISO9660 file table and companion `.hash` manifest, warns about missing and unused entries together or separately, and marks unused hash-only entries as ignored during source matching.

## 0.8.101 — 2026-09-03

### Added

- SkeleTool and DIC source-image scans accept NRG, MDS/MDF and CDI containers alongside ISO/BIN/IMG. Their first data track is prepared in a reusable local cache, excluding stored pregaps and container metadata and stripping interleaved subchannel bytes. Native raw sectors retain donor eligibility; cooked or synthesized frames remain payload-only for raw DIC recovery.

- Disc Evidence now retains volume-descriptor sequence and geometry, raw ISO9660/Joliet directory identifiers and record positions, Type-L/Type-M path-table ordering, and explicit primary-to-supplementary record pairs for mastering analysis.
- Evidence schema updates automatically queue existing catalogue units for evidence refresh and add dedicated ordering-analysis exports.

### Fixed

- DIC source-folder scans can read the Joliet namespace directly from a mounted optical disc and attach uniquely paired supplementary paths to already-verified source matches without requiring an extracted filesystem first.
- Exact primary ISO9660 matches from donor BIN/ISO images now retain their uniquely mapped Joliet pathname authority, allowing supplementary metadata synthesis instead of incorrectly reporting every matched file as lacking a trustworthy Joliet identity.

## 0.8.100 — 2026-09-03

### Fixed

- Joliet-to-ISO9660 matching now recognises numeric short-name aliases whose prefix contains valid punctuation, including names such as `Sam& Shara.bik` mapped to `SAM&SH~1.BIK`.
- Synthetic Joliet path tables and directory records now default to the mandatory case-sensitive UCS-2 ordering declared by `%/@`, `%/C`, or `%/E`; only mastering profiles with contrary evidence retain primary ISO9660 path-table order.
- Easy CD Creator masters retain their formatter-proven primary ISO9660 directory-record sequence while continuing to use UCS-2 path-table ordering.
- Paired XA masters with a non-sector-rounded SVD root and complete one-to-one primary-directory extent evidence retain primary ordering for both Joliet directory records and path-table numbering.

## 0.8.99 — 2026-09-01

### Changed

- Kept SHA-1 collection scans, Heads and Tails scans, Disc Evidence work, database access, and cache housekeeping away from the UI thread. Progress and activity logs are now batched so large scans keep the application responsive.
- First-track audio inspection now saves the original partial and a `.leading-zero-trimmed.partial` copy with complete leading zero PCM frames removed.
- Final-track audio inspection now saves the original partial and a `.trailing-zero-trimmed.partial` copy with complete trailing zero PCM frames removed.
- Audio trimming is aligned to 4-byte stereo PCM frames.
- CUE-aware audio partials now require adjacent matched AUDIO tracks. Singleton audio tracks and data-track boundaries are no longer used as partial anchors.

### Fixed

- Saving inspection partials is now controlled by the relevant option instead of being enabled implicitly during an audio edge-repair attempt.
- First-track under-dump partials stop at the adjacent audio-track anchor instead of extending into that track to reach the expected size.
