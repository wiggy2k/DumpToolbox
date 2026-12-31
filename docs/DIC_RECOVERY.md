# DiscImageCreator recovery

Use the DIC tab to rebuild a disc image from DiscImageCreator logs and matching files. The logs describe the target layout. Source folders and donor images supply missing file contents. Even with all files present, the image can lack bytes after the end of a file or original sector framing.

## Evidence files

| File | Purpose |
| --- | --- |
| `*_volDesc.txt` | Required primary ISO9660 paths, extents, sizes, timestamps and volume metadata |
| `*_disc.txt` | Track geometry and expected whole-image hashes when available |
| `*.img_EccEdc.txt` / `*.scm_EccEdc.txt` | Physical sector modes, framing, XA subheaders and explicit error evidence |
| `*_mainInfo.txt` | Preserved metadata sectors and drive-offset evidence |

Choose any companion log and DumpToolbox discovers the related files.

## Recovery workflow

1. Load the log set and create the synthetic raw skeleton.
2. Select one or more ordinary source folders, ISO Extractor outputs, or ISO9660/Joliet/UDF donor images.
3. Match sources and review mandatory/optional exactness requirements.
4. Rebuild. Matches and cumulative work are saved in `.dumptoolbox_dicstate.json` beside the logs.
5. Verify against supplied target hashes whenever available.

If the logs report C2 errors, see [C2 recovery](DIC_PLEXTOR_C2.md) for the required bitmap and output choices.

## Matching and filesystem policy

The logged primary ISO9660 structure remains authoritative. Source matching requires exact logical size and a conservative identity:

- exact primary path/name first;
- for CeQuadrat/WinOnCD only, a literal path that is also a plausible numeric-alias collision wins the tie only when every competing same-size payload is byte-identical;
- validated Joliet-to-primary projection when it is unique;
- ISO Extractor manifest identity for associated or colliding records;
- donor primary/Joliet evidence only under its stricter donor rules.
- UDF-only extractor/donor files by an unambiguous exact or conservatively projected pathname plus exact logical size.

The matcher does not accept size-only or arbitrary filename guesses. Validated user-visible names can rebuild otherwise missing Joliet directories and path tables without replacing primary extents or metadata.

## Donors and exactness

A cooked ISO or raw BIN/IMG can supply payloads. Same-disc primary metadata is copied only when PVD identity and volume label match. A UDF-only image has no comparable ISO9660 PVD, so it is always payload-only and never supplies filesystem metadata, Joliet identity, or raw-sector exactness. Mandatory donor regions include non-empty Associated File payloads, Extended Attribute Records, and ambiguous colliding non-associated records that a mounted filesystem cannot prove.

**Force matched Joliet names** treats every saved source-relative pathname on an accepted match as authoritative Joliet name/casing evidence, without projecting it back to the target's primary ISO9660 alias. This is useful when a mastering tool generated numbered collision aliases that cannot be reversed reliably. It does not bypass payload matching, file-size/extent checks, donor identity checks, or the requirement that every ordinary file have a saved pathname. The option is off by default.

UDF VAT/VDS history is intentionally not folded into logical file SHA-1 matching. Disc Evidence can preserve and compare those structures separately, but DIC cannot synthesize a byte-exact UDF mastering from a logical file tree or ordinary `*_volDesc.txt` evidence. Exact UDF reconstruction requires the original structural sectors or equivalent raw descriptor/VAT evidence.

## Special files and metadata

Nero masters are a special case. When exact `*_mainInfo.txt` directory-sector bytes contain Nero's embedded hidden `!!MSxxxx.NRI` record, DIC recovery recognises the project even though `*_volDesc.txt` does not list it as a normal file. If drive-offset evidence preserved the four private system-area bytes, they are used directly. Otherwise, once all required file payloads are present, DumpToolbox reconstructs the 32-byte sector-15 Nero record and solves the four bytes from the original whole-image CRC32. The candidate is committed only when the available DIC MD5/SHA-1 also matches; partial recovery cannot use the four bytes to compensate for unrelated missing data. Raw BIN reconstruction regenerates the affected EDC/ECC fields while preserving the logged sector framing.

A matched required NeroISO 0.02.03 or dual-name 0.02.05 NRI payload can also supply filename, size and extent references for ambiguous ordinary files. The record trailer's owner address must equal the logged required NRI extent; it is not a fixed format tag. References must agree with at least eight existing source matches, resolve uniquely inside proven parent directories, and provide complete required-file coverage. Recovery tests these assignments and bounded Joliet metadata choices privately; it saves them only after every original image hash verifies. Complete short-name allocator models are a fallback when usable NRI references are unavailable. Neither path accepts an unverified permutation.

The Nero CRC influence matrix may have dependent columns after raw EDC/ECC regeneration. Recovery enumerates a bounded set of CRC-equivalent values and checks every candidate against MD5/SHA-1. The same search is combined with pending Joliet/footer patches, so an incorrect initial directory layout cannot fix the private bytes prematurely. SkeleTool verifies the generated 32 KiB system area against its manifest SHA-1.

Empty files keep their distinct logged names even when they share an out-of-volume dummy address. Data-track selection retains those records because they own no payload sectors. When parsed volume-description addresses disagree with complete primary directory bytes, supplementary reconstruction uses the primary bytes for zero-length records.

Host filenames that Windows cannot represent are escaped reversibly during extraction and decoded during source path matching. The escapes carry names only. A malformed DIC record explicitly declaring an identifier length of zero is excluded from file requirements; valid records whose displayed name is empty remain distinct from this case.

Privately extracted classic resource forks can supply Associated payloads without an extraction manifest. Matching validates the resource map and exact size, then uses a retained leaf name with the recorded timestamp, a mutually unique timestamp, or a completely byte-identical candidate pool. Directory-record offsets and LBAs embedded in extraction filenames are ignored. Resource-fork availability does not imply that unlogged HFS catalogs, allocation data or other Mac filesystem contents can be regenerated.

Rock Ridge recovery can propose the canonical RRIP_1991A extension reference at a root SUSP continuation link proven by complete DIC directory bytes. Both-endian addresses, length and offset must agree. The target must be unoccupied and zero-assumed, with no conflicting logged bytes. The proposal is retained only when all original whole-image hashes match.

Joliet retries also test whether hidden child directories propagate their visibility flag to internal self and parent records. Logged metadata and file extents remain protected, and full-image hashes must verify before the candidate replaces the rebuild.

Ordering trials include lowercase-folded UCS-2 identifiers. Folding letters to lowercase puts leading underscores before alphabetic names, unlike uppercase-folded ordinal case-insensitive ordering. This changes comparison only; filename spelling is retained. Record and path-table orderings remain independent and require whole-image hash verification.

## Sector evidence

EccEdc records are indexed by physical order while their printed/header LBA is retained as separate evidence. Logged MSF, mode, XA copies, Mode 0, audio, fill recipes and known protection faults are preserved when positively identified. Unknown corruption is not guessed.

Exact raw-sector overrides and deterministic fill recipes take precedence over inferred content. Final output is always verified when target hashes are available.

After a complete rebuild fails verification, DIC recovery can test complete 2352-byte Main Channel captures from `*_mainError.txt`. A matching physical MSF address identifies whether a capture needs descrambling; an explicit `Skip descrambling` annotation keeps the captured bytes unchanged, including malformed framing and opaque tail data. Incomplete captures are excluded.

A second bounded trial can recover two adjacent bytes in the 104-byte Q-parity area. It applies only to ordinary Form-1 file sectors with unresolved logged ECC/EDC faults, with at most four eligible sectors. File data, headers, EDC and P parity remain intact. Whole-image CRC32 screens proposals, and every available original MD5/SHA-1 must verify before replacement. These trials require no source-image donor; failed proposals leave the rebuild unchanged.

## Optional companion mkisofs stamp

Select **Companion stamp source** in the DIC tab to supply an ISO, raw BIN/IMG, or UTF-8/ASCII file containing an extracted `MKI` build stamp from a compatible companion disc. This is a separate, explicit input from the same-disc donor. The field defaults to blank and is not saved as a global preference; clearing DIC inputs also clears it.

Recovery retains the companion's mkisofs version, options and parent paths. It substitutes the target's volume label, matching image/directory basenames, and local creation time from the logged primary descriptor. A compatible command uses `-V` and `-o`, with image and input basenames matching its volume label. Current labels and commands must be ASCII, with no spaces in the volume label. Windows and slash-separated paths are supported; arbitrary build paths are never inferred from the disc title, preparer or timestamp.

The target must have logged primary-descriptor and terminator captures, a mkisofs application identifier, and an unoccupied, zero-assumed sector immediately after its descriptor set. Exact captures, known zero/fill sectors, file extents and partial logged bytes are protected. Current recovery supports data images starting at LBA 0, in cooked 2048 or raw Mode 1/Mode 2 Form 1 framing. A standard `RRIP_1991A` block can be generated at the separately logged root SUSP/CE continuation link and tested jointly with the stamp.

This optional stage runs early after a complete rebuild fails verification. CRC32 screens candidates when supplied; a fresh complete-image calculation must match size and every supplied CRC32/MD5/SHA-1 before output replacement, with MD5 or SHA-1 required. A CRC match alone is never accepted. Failed or cancelled candidates leave the rebuilt output unchanged. No companion file payloads, name tables or unrelated metadata are copied, and the companion image is read-only.

### Shared recovery and verification inputs

Matching donor PVD bytes and a volume label do not establish identical directory metadata. Donor metadata copying restores every explicitly captured mainInfo payload byte, including partial drive-offset evidence, while allowing the donor to supply unproven bytes. This also repairs an already altered skeleton when the donor is matched again. Conflicts are reported, and raw framing and stronger final sector recipes remain in effect. Primary directory dates taken from these captures then guide ordinary Joliet synthesis; the final image must still be verified against its target.

Before donor identity checks, DIC can test native `mainInfo` payload captures against a complete 2352-byte source. It changes only captured bytes in supported Mode 1 or Mode 2 Form 1 payloads and regenerates their protection fields; other raw sectors remain unchanged. A cached copy becomes a donor only after its size, CRC32 and every supplied MD5/SHA-1 match the target. The original source is untouched. This can recover opaque descriptor bytes recorded in the logs without trusting an unverified source with a different PVD. It does not synthesize HFS metadata or convert cooked ISOs into raw evidence.

Resuming a prior working BIN can bypass donor matching. The normal Joliet preparation entry point therefore restores logged primary filesystem bytes before deriving directory metadata, so an older donor override does not survive a resumed rebuild. Preview-only operations do not write to their baseline image.

DIC can record sector 0 during successful drive-offset checks, but coverage depends on the drive, read path and alignment. The importer descrambles and stitches captured raw frames and derives their actual addresses from the CD headers. A TOC binary section labelled LBA 0 is not sector-0 evidence. Missing system-area captures do not establish that those bytes were zero.

DIC may also record a full `Last Sector` block in mainInfo during a conditional positive-offset F1/cache lead-out recovery path. The importer accepts a complete aligned 2352-byte capture only when its sync, MSF and base Mode validate against the final image LBA, descrambling it when necessary. Exact payload, upper Mode bits and protection bytes outrank generated framing. This named raw block is excluded from cooked-metadata parsing. Its presence in actual logs must be checked; the drive/read-path conditions are not guaranteed.

## Recovery after a mismatch

DIC can try alternate filename mappings, Joliet record order, path-table numbering, directory placement and padding. It can also combine compatible changes to sector framing, file-end slack and the area after the volume. Captured bytes and file contents take priority. A candidate must match the expected size and every supplied target hash before it replaces the rebuild.

Supply an image containing both ISO9660 and Joliet directory trees if extracted names alone leave the match ambiguous. The same matching rules are available in [ISO2BIN](ISO2BIN.md) when you supply DIC logs.

## Runtime reconstruction rules

GEAR masters can retain an earlier compact directory snapshot between the primary root and the current paired child directories. Recovery requires matching primary/Joliet paths, a short zero-assumed gap and the recorded GEAR identity. It tests copied directory templates with bounded file-pointer shifts. A CRC influence basis screens a shared time-of-day while retaining the recorded year, month, day and timezone; all original strong hashes must verify. Ordinary payload bytes remain intact.

Periodic gap/slack trials require the same nonuniform two-byte motif in at least three complete logged captures outside file payloads and filesystem metadata. They respect declared volume bounds and stronger sector recipes, and test a gaps-only alternative when file tails differ. No trial is saved without full hash verification.

- `EOFSlackRules.ini` contains mastering-specific post-EOF residue-copy rules. `ApplyMode=Direct` is reserved for fully reproduced observations; `ApplyMode=HashTrial` tests the zero-filled baseline and matching residue candidates only when an expected whole-image hash is available. No verified match leaves normal zero-filled slack.
- Bounded EOF rules may specify `TailBlockSize=512` or `1024`, `MinimumFileLengthBytes`, and `RequireSameFileSource=true`. They copy only from EOF to the next block boundary, retain all later bytes, reject multipart files when a same-file source is required, and must use `HashTrial`. The OMI QuickTOPiX 1.02 observation uses a 128-sector displacement and a 512 KiB minimum; it proves part of the tail rather than all mastering residue.
- `JolietNamingRules.ini` contains mastering-specific Joliet-to-primary naming profiles. Profiles can also select file versioning (`Version1` or `None`), directory-record ordering, path-table ordering, and the safety-gated `OpaqueTildeAlias`/`HexOrdinalAlias` families. Opaque tilde aliases are considered only after exact and deterministic projections find no candidate; generic conservative projection remains the fallback when no mastering profile matches.
- The PrimoCD/PrimoDVD naming profile selects `;1` file versions and preserves primary directory-record and path-table order. Its explicit hexadecimal-alias matcher also recognises a space encoded as `0` in the original three-character prefix, as in `EC install cd movie01.mpg` → `EC0_0004.MPG`. Complete-path, extension, size and reverse-uniqueness checks still constrain source matching. This naming profile does not imply a unique XA sector-header or post-volume-tail layout.
- Deleting either file causes current defaults to be recreated on next use. Existing files are not overwritten automatically.
- ISOCD/Pantaray FS/TM payload repair is shared with SkeleTool and never overwrites conflicting non-zero bytes.
