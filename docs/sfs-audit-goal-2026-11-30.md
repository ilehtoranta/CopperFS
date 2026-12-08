# CopperSFS audit goal (2026-11-30)

Read-only audit of CopperSFS (SFS\0 and SFS\2) at `c7291ab`, covering
correctness, durability, DOS packet behaviour, performance, tests and docs.
Nothing was built or run during the audit. Every finding comes from reading
code and docs. The ones marked *spot-checked* were re-read against source when
this file was written. Line numbers refer to `c7291ab` and will drift.

Execute the steps in order, one commit per step, and A/B each one against
original SmartFileSystem 1.279 under Kickstart 3.1 wherever a reference
exists. Where this file says "1.279 value TBD", measure the reference first
and match it. Don't assume the value written here.

## Ground rules (from AGENTS.md)

- Keep the on-disk formats, packet ABI, journal policy and ordering
  unchanged unless a step explicitly says otherwise. Native code stays
  allocation-free with single-owner mount execution.
- Each step: `dotnet build CopperFS.slnx -c Release` and
  `dotnet test CopperFS.slnx -c Release`. For native changes, rebuild the
  affected handlers (SFS, SFS2 and their profiles) and run CopperStart's
  native replay tests.
- Report host, native and full-ROM coverage separately. Skipped
  media/ROM tests count as not passing.
- Tests must be deterministic: no Stopwatch, timeout or `WaitForExit(n)`
  values that can change an assertion or end a loop.
- No packages or ROM publication from this work.

## Summary

| Area | Critical | High | Medium | Low |
|---|---|---|---|---|
| Durability / recovery | 1 | 3 | 6 | 5 |
| DOS packets / semantics | 3 | 6 | 11 | 6 |
| On-disk core | 0 | 5 | 5 | 8 |
| SFS\2, tests, tooling, docs | 0 | 4 | 13 | 5 |
| Performance | - | 7 | 6 | 4 |

Several findings were reported by more than one auditor and are merged below.
The headline problems:

1. Manual TRIM in the default buffered build can UNMAP blocks that the
   durable state still references.
2. SFS never writes object dates.
3. ExNext returns 213 once the current entry is deleted, so `Delete #?`
   stops after one file.
4. Notifications don't work on SFS volumes: they go through the FFS resolver.
5. Soft links can't be followed, read or deleted.
6. None of the CopperFFS audit fixes reached the SFS-specific paths. None of
   the 21 `*ReferenceTests.cs` run against SFS media.

---

## Phase 0: test infrastructure (prerequisite)

### Step 1. SFS reference lane for the `*ReferenceTests`

- **Finding:** all 21 `tests/CopperFS.Kickstart.Tests/*ReferenceTests.cs`
  boot `Run(root, "ffs", ...)` under `COPPERFS_FFS_HANDLER`. SFS A/B
  coverage against 1.279 exists only in
  `OriginalHandlerCorrectnessTests.SharedMutationsAndEveryCleanHandoff("sfs")`,
  `ForeignStartupTests` and the SFS2 recovery tests.
  `ClassicGroupHandoffTests` covers only `ffs` and `ofs`.
- **Fix:**
  - Add an `SfsReferenceFact`/`Theory`, gated on `COPPERSHARP_KICKSTART31_ROM`
    and `COPPERFS_CORRECTNESS_MANIFEST`. It runs each probe with the
    manifest's `sfs` Original handler (1.279) and then the Candidate, on
    `ReadMedia.Sfs()` and an SFS\2 image, with the probe paths parameterized.
  - Date probes must set the guest clock first (`TR_SETSYSTIME`). The
    emulated clock starts at 1978, which hides missing date stamps.
- **Done when:** the lane exists and runs at least one existing probe
  (ExNext) for sfs and sfs2. Later steps add their probes to it.

### Step 2. CI and test hygiene

- **Findings:**
  - `.github/workflows/build.yml:31` tests only `CopperFS.slnx`. It never
    compiles `CopperFS.Kickstart.Tests`, `CopperFS.Native.Tests`, or
    `CopperFS.Amiga` with `COPPERSTART_NATIVE_SFS2`; only
    `NativeSfs2Bridge.Disabled.cs` builds.
  - `Sfs2WriteTests.cs:280` (`if (path is not null) Inspect(...)`) passes
    silently instead of skipping.
  - `Sfs2ReadOnlyTests.cs:12` refers to a nonexistent
    `CopperSFS.Sfs2Reference` tool.
  - Timing-dependent tests:
    - `ImageCheckerCommandTests.cs:21` (30 s CTS).
    - `SfsImageCheckerTests.cs:121` (`WaitForExit(10000)`).
    - `WideMountRomTests.cs:83`, `OriginalHandlerCorrectnessTests.cs:306`,
      `SequentialReadThroughputTests.cs:205` and
      `StorageMatrixThroughputTests.cs:229`: `Elapsed` ends the emulation
      loop.
    - `AmigaSmartFileSystemTrimTests.cs:269-302`: five threads with 5-minute
      waits, duplicating the deterministic `All120Orders...` test.
- **Fix:**
  - Add a managed-only CI matrix that builds `CopperFS.Amiga` for every
    documented profile (SFS, SFS2 owned, grouped, CSUN, strict) and compiles
    both ROM test projects.
  - Convert conditional passes to skips and fix the skip message.
  - Use frame or cycle budgets only. Run the checker in-process. Delete the
    threaded trim test.
- **Done when:**
  - CI fails on a compile error in any README-listed profile.
  - No `Stopwatch`/`Elapsed`/`WaitForExit(n)`/`TimeSpan.From*` value
    influences an assertion or loop exit in the SFS test projects.

---

## Phase 1: critical correctness

### Step 3. Manual TRIM must not discard blocks a durable checkpoint references *(Critical, spot-checked)*

- **Evidence:**
  - `src/CopperFS.Amiga/NativeSfsTrim.cs:101-112`: the group flush before
    reclaiming is compiled only under `#if COPPERFS_SFS_GROUPED`. The default
    classic build is buffered TRST and still stages groups
    (`NativeSfsTrstGroup.cs:158`, `AmigaSmartFileSystemTrstGroup.cs:274`).
  - `AmigaSmartFileSystemTrim.cs:73-74` calls `Flush`, but the native
    `Flush()` returns true while an overlay is attached
    (`NativeAmigaFileSystem.cs:4431`: `if (RedoOverlay.IsNotNull) return true;`).
  - Bitmap reads then see the accepted, not durable, bitmap.
  - Groups retire blocks that are still reachable on disk
    (`AmigaSmartFileSystemTrstAllocation.cs:7`,
    `AmigaSmartFileSystemTrstRootInstall.cs:89`).
  - SFS\2 already guards this (`AmigaSmartFileSystem2Trim.cs:71`).
- **Scenario:** overwrite a file, run CopperTrim within the 5 s window, then
  lose power. The durable extent tree or data then points at discarded
  sectors.
- **Fix:**
  - In `TrimWindowCore`, refuse when `p.RedoOverlay.IsNotNull` or an
    acknowledged checkpoint is pending, matching SFS\2.
  - Flush pending groups in `NativeSfsTrim.ExecuteRecord` whenever
    `COPPERSTART_SFS_TRST_BUFFERED` is set.
  - Make native `Flush()` fail, or assert, with an overlay attached, and
    audit every barrier caller.
- **Done when:**
  - A new host `TrstGroupTrimTests` stages a relocating overwrite via
    `WriteTrstGroup`, then calls `Trim`. The trim is refused or issues zero
    discards inside the old extent. After a crash before
    `FlushTrstGroup`, the old content reads back.
  - The same sequence in the default handler profile under full ROM, with
    `TrimProfileIoHook`, issues no UNMAP inside live blocks.

### Step 4. Stamp object dates *(Critical, spot-checked)*

- **Evidence:**
  - `AmigaSmartFileSystemWriteCore.cs:1076-1079` clears the record and never
    writes `datemodified` (`at+20`). Only `SetDate` (`:1951`) does.
  - `Work` has no time fields. `InitializeSmartWriteWork`
    (`NativeAmigaFileSystem.cs:1611`) never calls DateStamp.
  - Close-time stamping explicitly skips Smart volumes
    (`NativeAmigaFileSystem.cs:3281`).
  - SFS\2 needs the same audit.
- **Impact:** every new or modified file and directory shows 01-Jan-78.
  Backup, make, `List SINCE` and Workbench sorting all break.
- **Fix:**
  - Add a now/stamp time to the SFS and SFS\2 `Work`, filled like FFS
    `InitializeWriteWork`.
  - Stamp on insert, and on write, resize and truncate (or close of a
    changed handle, matching 1.279).
  - Stamp parents exactly where 1.279 does.
  - Cover the strict, TRST, grouped and owned paths.
- **Done when:** a `DateStampReferenceTests` port in the Step 1 lane, with
  the clock set, gives the same changed-object/date vector as 1.279 for
  create, write+close, mkdir, delete and rename, on SFS\0 and SFS\2.

### Step 5. ExNext survives delete, recycle and rename of the current entry; forward order *(Critical, spot-checked)*

- **Evidence:**
  - `AmigaSmartFileSystemCore.cs:639,666`: the resume key is the last
    returned node. When that node is gone, the scan ends with
    `DiskNotValidated`.
  - Every mutation clears the lock cursors
    (`NativeAmigaFileSystem.cs:1513-1517`), so the slow path always runs
    (`AmigaSmartFileSystemDirectoryCursor.cs:48`). On recycling volumes a
    delete is a move, so the node is never found.
  - Order within a container is reversed (`AmigaSmartFileSystemCore.cs:657`,
    `DirectoryCursor.cs:78`), unlike the read-only core and 1.279.
- **Fix:** store a container-block/record-ordinal resume position in the lock
  cursor and keep it across deletes of the cursor's own entry. ExciseObject
  compacts the next record into the freed offset. Return 213 only when the
  container itself is invalid. Iterate forward.
- **Done when:** ExNext probes in the Step 1 lane match 1.279 for names,
  count and final IoErr in these cases:
  - 60 files, each deleted right after it is returned;
  - rename-while-listing;
  - a recycling volume.

### Step 6. File notification on SFS volumes *(Critical, spot-checked)*

- **Evidence:**
  - `NativeFileSystemNotifications.cs:21` uses `AmigaDiskFileSystemCore.Resolve`
    and `:139` uses `Header` (both FFS), called from `MutateSmart` (`:1932`)
    and close (`:3285`).
  - `ForeignStartupTests.cs:120` asserts the failure (`DiskNotValidated`).
- **Impact:** StartNotify fails with 213, and every SFS mutation re-resolves
  every watch.
- **Fix:** route resolve and parent lookup through
  `NativeSfsExtension.ResolveInformation`/`Describe`, cache keys as CopperFFS
  `4ab789e` does, and update the ForeignStartup expectation.
- **Done when:**
  - `NotifyReferenceTests` probes on SFS\0 and SFS\2 match 1.279 for
    write+close, create, delete, rename, parent directory and absent path.
  - With 8 idle watches, a mutation adds 0 metadata reads.

### Step 7. SFS\2: a failed group publication must not drop acknowledged writes *(High)*

- **Evidence:** `AmigaSmartFileSystem2TrstGroup.cs:161` detaches the overlay
  and sets state 2 before the commit. `:178` returns false with no overlay.
  `RecoverTrstGroup` (`:189-196`) then discards the group. Classic SFS keeps
  the overlay and retries (`AmigaSmartFileSystemTrstGroup.cs:426,433`).
- **Fix:** keep the overlay attached, mark the group as publication-failed,
  recover the disk and retry the commit, as classic SFS does.
- **Done when:** an `Sfs2TrstGroupTests` case fails the first journal-page
  write and then lets I/O succeed. The accepted data is durable after the
  next flush, with no loss while the machine stays up.

### Step 8. Soft links (SFS\0 and SFS\2)

- **Evidence:**
  - `AmigaSmartFileSystemCore.cs:311`: an intermediate link component gives
    212. At `:323` and `:354` the final component returns the link node
    unflagged.
  - Delete refuses links in both writers
    (`AmigaSmartFileSystemWriteCore.cs:1803`,
    `AmigaSmartFileSystem2WriteCore.cs:1244`).
  - ReadLink and MakeLink return 209 on SFS (`NativeAmigaFileSystem.cs:3486,3519`).
  - `SfsImageChecker.cs:270` rejects links.
- **Impact:**
  - Links created by 1.279 are listed (type 3) but can't be followed or
    deleted, and neither can their parent directories.
  - FindInput reads the link block as file data, and FindOutput truncates
    it.
- **Fix:**
  - Return `ERROR_IS_SOFT_LINK` (233) from Locate and Open (not from Delete,
    Rename or Set*).
  - Implement READ_LINK from the SLNK block; verify the layout against the
    1.279 sources.
  - Delete a link by freeing its object and SLNK admin block.
  - Add MakeLink SOFT. For hard links, return whatever 1.279 returns.
  - Teach the checker about links.
- **Done when:** the soft-link subset of `LinkReferenceTests` matches 1.279 on
  SFS\0 and SFS\2: lock through a link, open, Examine type, ReadLink buffer
  and length, delete link, `Delete dir ALL`, MakeLink SOFT. The checker
  accepts the resulting volumes.

---

## Phase 2: high and medium correctness

### Step 9. Lock and open-mode rules (CopperFFS `c1a81b5` equivalents)

- **Evidence:**
  - `NativeAmigaFileSystem.cs:1901,1912`: FindUpdate opens exclusive.
  - `:1938`: Rename is refused when any lock or handle is open.
  - `:1930`: CreateDir returns a shared lock.
  - `:2418`: SetDate is refused under an exclusive lock; that is the FFS
    rule, unverified for SFS.
- **Fix:** `InUse(state, found, action != FindUpdate)` with access 0 for
  FindUpdate; the same `action != RenameObject` rule as FFS; an exclusive
  CreateDir lock. Each subject to the A/B.
- **Done when:** the `LockReferenceTests` packet matrix in the Step 1 lane
  matches 1.279. That includes rename under shared and exclusive locks and
  an open file, plus the CreateDir row.

### Step 10. Packet argument decoding

- **Evidence:**
  - SET_DATE guesses a BPTR first (`NativeAmigaFileSystem.cs:2424`); FFS
    fixed this in `f46238d`.
  - SET_COMMENT reads the BSTR length before validating it (`:2434`).
- **Fix:** use the FFS CPTR branch (`:2362`) in `SetSmartMetadata`, and
  validate the comment BPTR first.
- **Done when:** `DateReferenceTests`' DateProbe on SFS matches 1.279,
  including the chip-RAM stamp case. A bad comment BPTR returns what 1.279
  returns.

### Step 11. One per-format limits table

- **Evidence:**
  - Name limit is 100 in `AmigaSmartFileSystemCore.cs:306`,
    `AmigaSmartFileSystemWriteCore.cs:826` and the checker, and 96 for the
    recycled stem (`AmigaSmartFileSystemRecycling.cs:73`).
  - The read-only core uses 107 (`AmigaSmartFileSystemReadOnlyCore.cs:247,518`).
  - Block size above 32 KiB is accepted by `AmigaVolumeGeometry.cs:21`,
    `CanFormat` and Core `RootView`. The read-only core rejects it
    (`:180`); the checker allows 65536.
- **Impact:** 101–107-character names written by 1.279 are listed but can't
  be opened, renamed or deleted. Format can create volumes that 1.279 refuses.
- **Fix:** one shared table: name 107 (1.279 value TBD), comment length and
  block size ≤ 32768, used by both cores, the formatter and the checker.
  Check that InsertObject sizing still fits a 512-byte container.
- **Done when:**
  - Host tests: a 107-character name can be created, resolved, renamed and
    removed, and 108 gives 210. Format with 65536-byte blocks fails.
  - ROM test: a 107-character file created by 1.279 opens and deletes
    under CopperSFS.

### Step 12. Recycling: purge, limits and SFS\2

- **Evidence:**
  - SFS\0 recycling is on by default (`AmigaSmartFileSystemFormatCore.cs:20`),
    but nothing ever purges `.recycled`.
  - `AmigaSmartFileSystemRecycling.cs:74,87`: after 4,096 name collisions,
    delete fails with 203.
  - The SFS\2 writer ignores the recycling flag entirely
    (`AmigaSmartFileSystem2WriteCore.cs:1216-1265`; no `Recycl` matches in
    SFS2 sources). Deleting inside `.recycled` leaves the root counters stale
    and the checker then rejects the volume. Renames into `.recycled` are
    allowed, and MODE_NEWFILE truncates instead of recycling.
- **Fix:**
  - Purge the oldest recycled files within the same transaction when
    1.279's limits are exceeded or allocation would fail (thresholds TBD
    from 1.279).
  - Remove the collision cap.
  - Port the recycling helpers to SFS\2 as shared format-generic code. At
    minimum, keep the counters correct and refuse renames into node 2.
- **Done when:**
  - Host tests: repeatedly deleting a file larger than the free space still
    lets a later write succeed; 5,000 deletes of one name succeed; an SFS\2
    image with flag 64 recycles, keeps its counters right and passes the
    checker.
  - ROM test: `.recycled` contents and counts match 1.279.

### Step 13. Device-error reporting and capability probing

- **Evidence:**
  - `RecordDeviceError` and the single write retry are under
    `#if COPPERFS_FFS_HANDLER` (`NativeAmigaFileSystem.cs:4082-4094`,
    `:5286-5296`), so SFS reports every device error as 213.
  - `:4426` treats any `TD_PROTSTATUS` error (including `IOERR_NOCMD`) as
    write-protected.
  - `:4436`: a device without `CMD_UPDATE` can never commit.
- **Fix:**
  - Share the error capture and retry with the SFS run loop, and map
    `DiskNotValidated` to the device error in `ReplyClassicPacket`.
  - Treat `IOERR_NOCMD` from `TD_PROTSTATUS` as writable, and from
    `CMD_UPDATE` as success, remembered per mount.
- **Done when:**
  - The `DeviceErrorReferenceTests` probe on SFS matches 1.279.
  - A single transient write failure commits without recovery.
  - Stub devices that reject commands 15 or 4 can still write and commit.

### Step 14. Degraded modes: persistent write errors and write-protect with pending state

- **Evidence:**
  - `NativeAmigaFileSystem.cs:4457-4459` keeps all images after an error.
  - `:3400-3413`: while recovery is pending, every media packet, reads
    included, gets `DiskNotValidated`.
  - `SetInhibited` (`:3324`) refuses when `FlushSmart` fails.
  - `FlushTrstGroup` returning 214 (`AmigaSmartFileSystemTrstGroup.cs:415`)
    sets recovery pending (`:1647`).
  - A dirty volume on protected media is hidden
    (`AmigaSmartFileSystemWriteCore.cs:398,402`, `AmigaSmartFileSystemCore.cs:92`).
- **Fix:**
  - Serve reads from the overlay or queue while recovery is pending.
  - Bound retries, then enter a read-only needs-repair state.
  - Allow Inhibit once a published journal is durable.
  - On protected media with a valid journal, replay into a read-only RAM
    overlay.
  - Report 214 only for mutations.
- **Done when:**
  - Full ROM with a permanently failing LBA: Read and Examine work,
    `Inhibit(TRUE)` succeeds, and 1.279 mounts afterwards.
  - Toggling protection with a pending group keeps reads working.
  - Host test: a published-TRST image with `WriteProtected()=true` reads the
    rolled-forward state and issues no writes.

### Step 15. Media change detection

- **Evidence:** no `TD_CHANGENUM`/`TD_ADDCHANGEINT` outside
  `Cpx4/NativeCpxMedia.cs`. `InvalidateMedia()` (`:5356`) has no callers, and
  `COPPERSTART_CLASSIC_REMOVABLE` is never defined in this repo.
- **Scenario:** a CF or ZIP swap during the 5 s window lets disk A's bitmap
  and containers be written to disk B.
- **Fix:** add a change interrupt or poll `TD_CHANGENUM` on each packet and
  timer tick. On a change, drop RAM state and never write to a disk whose
  root identity doesn't match. Refresh or recreate the volume node.
- **Done when:** a full-ROM swap during a pending group leaves disk B
  byte-identical, disk A recovers to a valid state, and DOS sees the new
  volume.

### Step 16. Inhibit edge cases (shared with FFS)

- **Evidence:**
  - `NativeAmigaFileSystem.cs:3356`: when the remount fails, the inhibited
    flag is never cleared.
  - `:3391-3396`: while inhibited, SFS returns 226 and still answers Info
    from disk (FFS uses `RefuseInhibited` codes).
- **Fix:** clear the flag and use the NotADosDisk gate on remount failure.
  Use 1.279's inhibited codes and a busy-style Info.
- **Done when:** `InhibitReferenceTests` on SFS, plus a corrupt-root-while-
  inhibited case, match 1.279.

### Step 17. Format and unformatted partitions in the standalone handler

- **Evidence:**
  - ACTION_FORMAT returns 209 outside `COPPERFS_FFS_HANDLER`
    (`NativeAmigaFileSystem.cs:3895`).
  - `NativeFileSystemFormat.cs:1` is `#if COPPERSTART_FULL_FILESYSTEM_EXTENSION`,
    which nothing in this repo defines.
  - On mount failure the DOS type is set to 0 (`:497`), and
    `NativeSfsStandaloneHandler.cs:41` then exits.
- **Fix:** compile the formatter into the SFS standalone build (SFS\0 and
  SFS\2). Keep the task alive with DOS type 0 behind the NotADosDisk gate
  (`:3378-3386`).
- **Done when:**
  - The `FormatPacketReferenceTests` variant (Inhibit, FORMAT `SFS\0`,
    uninhibit, Info) matches 1.279.
  - Booting with a zeroed partition answers Lock with 225 and accepts FORMAT.

### Step 18. Robustness against damaged or hostile images

- **Evidence:**
  - Loops in the writable cores are bounded only by the block count:
    - `AmigaSmartFileSystemCore.cs:218,328,381,443,640`;
    - `AmigaSmartFileSystemWriteCore.cs:1193,1626`;
    - `AmigaSmartFileSystem2WriteCore.cs:816,1088`.

    The read-only core uses depth < 32 and back-pointer checks
    (`ReadOnlyCore.cs:320,524,577`).
  - Extent bounds are unchecked: `AmigaSmartFileSystemCore.cs:434`; 32-bit
    wrap in `diskBlock` at `:529,547`. `WriteCore.cs:1172` permits reserved
    blocks and `BlockCount-1`.
  - Unknown object bits (hard link 32, ringlist 8) are treated as files.
  - Reader and writer use different end-of-records sentinels
    (`WriteCore.cs:846` vs Core `Scan`).
  - `RemoveHash` recomputes the hash from the name instead of using the
    stored `hash16` (`WriteCore.cs:1654-1656`).
  - TRST replay doesn't reject targets equal to the marker, the journal
    chain, block 0 or the last block (`AmigaSmartFileSystemNativeRecovery.cs:75`).
  - SFS\2 parsing has only hand-picked damage tests.
- **Fix:**
  - One shared depth limit of 32 with strictly decreasing stride, plus
    back-pointer checks.
  - Extent range checks (`key >= Reserved`, `count <= BlockCount-1-key`).
  - Refuse unknown types with 212, or mount read-only.
  - One shared record validator. Use `hash16` in `RemoveHash`.
  - Validate replay targets before the apply pass.
- **Done when:**
  - Host tests for both formats: self-referencing node, extent cycle and
    two-container cycle each return 213 within 100 block reads.
  - An extent pointing at `BlockCount-1` or near `0xFFFFFF00` returns 213 on
    Read and Write and leaves the root unchanged.
  - A crafted journal fails validation before any write.
  - A deterministic fixed-seed mutation fuzz test over SFS\0 and SFS\2
    images (read core, `Sfs2MountContext.Mount`, `Sfs2MetadataStore`,
    Recover) asserts no exception, bounded I/O and no writes on read paths.

### Step 19. Missing standard packets

- **Evidence:** on SFS these return 209:
  - RENAME_DISK (`:3490`; `RelabelPacket` calls FFS-only
    `AmigaFfsWriteCore.Relabel`);
  - SET_OWNER (`:3494`);
  - WRITE_PROTECT (`:2236`);
  - EXAMINE_ALL (`:3507-3512`, only under `COPPERFS_FFS_HANDLER`);
  - DIE, SERIALIZE_DISK and GET/FREE_DISK_FSSM.
- **Fix:**
  - Add an SFS root-object relabel, reusing the standalone `dol_Name` swap.
  - Add UID/GID record edits.
  - Make the soft-protect path unconditional.
  - Generalize `ExamineAllPacket` over the SFS cursor (ED_NAME..ED_OWNER,
    match string, hook, small buffer).
  - Decide DIE/SERIALIZE/FSSM from 1.279's replies.
- **Done when:** the MiscPacket, `ExAllReferenceTests` and
  `ErrorCodeReferenceTests` probes on SFS\0 and SFS\2 match 1.279, including
  values after remount.

### Step 20. FIB and Info parity

- **Evidence:**
  - Root Examine takes `fib_Size` and `fib_NumBlocks` from `firstdirblock`
    (`AmigaSmartFileSystemCore.cs:598`); SFS\2 returns 0.
  - The root is reported as ST_ROOT, while FFS was changed to ST_USERDIR.
  - `/` above the root silently stays at the root (`:302`).
  - Info NumBlocks is `BlockCount-Reserved-1` (`:3765`); `id_InUse` and
    `id_UnitNumber` are 0; `.recycled` accounting is unverified.
- **Fix:** size 0 for every directory. Take ST type, NumBlocks and the Info
  formulas from the A/B.
- **Done when:** the `FibReferenceTests` probe (root, directory, empty and
  non-empty file, link), `Lock(":/")` and a field-by-field DiskInfo probe on
  fresh and filled volumes all match 1.279.

### Step 21. On-disk detail parity with 1.279

- **Evidence:**
  - The AdminSpaceContainer `bits` byte is written as 32 by the formatter
    (`FormatCore.cs:42`) but as 2 by the writer (`WriteCore.cs:775`).
  - Admin allocation needs 32 contiguous free blocks, and empty admin
    spaces are never returned (`:745,1693`).
- **Fix:** match 1.279's value and allocation policy.
- **Done when:** in an A/B that forces a second admin container under each
  handler, byte 20 matches. The CopperSFS-written volume passes 1.279 plus
  SFSCheck. A fragmented nearly-full image creates files whenever 1.279 does.

### Step 22. Remaining durability details

- **Evidence:**
  - TRST records never set the clear-block flag (`AmigaSmartFileSystemTrst.cs:394`),
    and replay keeps unchanged words from disk. After a TRIM, the device may
    return different junk unless LBPRZ is set (`AmigaScsiUnmap.cs:31` checks
    only LBPU).
  - Strict `ExecuteTrst` reports failure after publication but rolls
    forward (`AmigaSmartFileSystemTrst.cs` ~:20).
  - SFS\2 OOM fallback: `NativeSfs2Bridge.cs:196-208` reports a durably
    committed write as failed when the re-mount fails, and ignores the
    `InitializeTrstGroup` result.
  - `NativeSfsTrstGroup.cs:186` silently reinitializes after a failed
    `ExecuteTrst`.
  - Strict-mode readers may see a partly rolled-back state through the
    `ObjectView` fast path (`AmigaSmartFileSystemCore.cs:167,269`).
- **Fix:**
  - For targets free in the durable bitmap, encode against a zero image
    with the clear flag set, or discard only when LBPRZ is set.
  - Report success after an in-place roll-forward.
  - Separate the commit result from the re-mount result.
  - Assert group state 0 before reinitializing.
  - Gate the fast path on transaction readability.
- **Done when:**
  - A `TrstCodecTests` crash test with randomized unmapped reads recovers
    byte-exact.
  - Fault-injection tests for the roll-forward and OOM-remount paths return
    success with `actual == length`.
  - A DiskFull injected inside Rename is invisible to Resolve.

### Step 23. SFS-specific packets

- **Evidence:** only the private `CSTR` trim packet exists. ACTION_SFS_QUERY,
  SET, DEFRAGMENT_*, READ_BITMAP, LOCATE_OBJECT, SFS_FORMAT and
  SET_DELETEFILE all return 209.
- **Fix:** start with ACTION_SFS_QUERY (read-only), then SET_DELETEFILE and
  READ_BITMAP. Defragment last, if at all.
- **Done when:** SFSquery output matches 1.279. Each later packet gets its
  own A/B probe.

---

## Phase 3: performance

None of these is measured yet. Each step first adds its benchmark,
calibrated against 1.279 in the Kickstart harness.

### Step 24. SFS\2 ExNext cursor and enumeration cache *(High gain)*

- **Evidence:**
  - Every SFS\2 ExNext rescans from the first container and re-descends
    the node tree (`AmigaSmartFileSystemReadOnlyCore.cs:793-807`).
  - `NativeSfsExtension.cs:549` bypasses the classic cursor and the
    32-bucket cache.
  - Classic falls back to O(n): it has fixed capacity 32 per container
    (`NativeSfsExtension.cs:818`) and zeroes the cursor after a cache hit
    (`:752`).
- **Fix:** port `DirectoryCursor` to SFS\2 (lock private words 40..55 plus
  the entry array at +88). Return entries from the container in hand. Route
  SFS\2 through the cache. Keep the classic cursor across cache hits and
  size entries by `blockBytes/27`.
- **Done when:** listing 24, 64 and 500 entries on SFS\2 is at or below 1.0×
  1.279 cycles with flat per-entry cost. A 4 KiB-block, 500-entry classic
  directory listed twice with an interleaved Lock doesn't regress on the
  second pass.

### Step 25. SFS\2 hashed name lookup *(High gain)*

- **Evidence:** `AmigaSmartFileSystemReadOnlyCore.cs:515-540` walks every
  container. The classic path uses `ResolveHashed` (`AmigaSmartFileSystemCore.cs:315`),
  and the SFS\2 writer maintains HTAB blocks.
- **Fix:** use the HTAB at object +12 with chain-follow, and fall back to the
  linear walk only when there is no table.
- **Done when:** Lock of the last-created name in 100- and 1,000-entry
  directories is at or below 1.279 in both cycles and read commands, and
  `Sfs2ReadWriteThroughputWithinTenPercent` doesn't regress.

### Step 26. Narrow cursor invalidation on Write *(High gain)*

- **Evidence:** `NativeAmigaFileSystem.cs:267-271` makes `Write` a
  `SmartMutation`. `:3389` and `:1497,1513-1517` then wipe every read
  cursor, ExNext cursor and the enumeration cache, O(open objects) per
  packet. A read-A/write-B copy re-walks A's extents on every packet.
- **Fix:** for in-place writes and extensions of existing extents, invalidate
  only the writing handle and its parent's enumeration entries. Alternatively,
  add a metadata revision bumped only on tree-shape changes.
- **Done when:** a same-volume copy benchmark (1 MiB source with 1 and 64
  extents, 8 KiB and 64 KiB packets) is at or below 1.279, with 0
  source-side metadata reads per packet after the first.

### Step 27. Object create without a full node-tree scan *(High gain)*

- **Evidence:** `AmigaSmartFileSystemWriteCore.cs:885-893` re-copies the
  index block for each slot and recurses into every child, ignoring the
  full bit that `UpdateNodeFullness` (`:976`) maintains. A full tree is
  scanned twice. SFS\2 does the same at `AmigaSmartFileSystem2WriteCore.cs:544-592`.
  N creates cost O(N²).
- **Fix:** use `View` instead of `Read`, skip pointers with bit 0 set, and
  keep a RAM first-free-leaf hint. Verify the full-bit semantics against
  1.279 `nodes.c`.
- **Done when:** creating 2,000 files on a volume with 10k objects keeps
  per-create cycles flat (±10% between the first and last 100) and at or
  below 1.279, with under 10 block reads per extra create. The handoff
  tests pass.

### Step 28. Allocation: rotating cursor, bitmap summary, run allocation *(High gain)*

- **Evidence:**
  - `AmigaSmartFileSystemBatchedWrite.cs:476-479` probes `preferred` and
    then restarts at `ReservedBlocks`.
  - SFS\2 scans block by block from `ReservedBlocks`, with two divisions per
    probe (`AmigaSmartFileSystem2WriteCore.cs:334-337,397`).
  - SFS\2 `Resize` (`:1599-1613`) and classic SetFileSize
    (`AmigaSmartFileSystemWriteCore.cs:2290-2292`) allocate and journal per
    block, re-walking the extent chain each time.
  - Admin allocation probes bit by bit (`:745-750`, SFS\2 `:405`).
- **Fix:**
  - Scan forward from the cursor and wrap.
  - Keep a RAM-only per-mount bitmap summary (u16 free count per bitmap
    block) updated by `Mark`/`MarkDataRun`.
  - Use word-wise `FindFreeRun` everywhere.
  - Make Resize and SetFileSize allocate runs, with multi-block zero writes.
- **Done when:** on an 80%-full fragmented 128 MiB image with two
  interleaved writers (extending `LargeWritePerformanceTests`):
  - allocation cycles are at or below 1.279, with ≤ 2 bitmap reads per run;
  - SetFileSize +1 MiB issues ≤ 64 write commands;
  - a 200-directory mkdir benchmark stays flat.

### Step 29. Write-side extent cursor and seek *(High/Medium gain)*

- **Evidence:**
  - `AmigaSmartFileSystem2WriteCore.cs:1446` calls `FileBlock` on every
    loop, with a full descent per extent (`:795-810`). Classic
    `FileBlockView` does the same (`WriteCore.cs:1157-1180`).
  - Reads restart from the first extent on a backward seek
    (`ReadOnlyCore.cs:684`).
  - The SFS\2 node search is linear (`:594`), while classic uses binary
    search.
- **Fix:** keep a per-handle write cursor that expires on tree-shape changes
  (see Step 26). Walk back via `previous` on backward seeks, and
  binary-search SFS\2 nodes.
- **Done when:** in the default profile, 64 KiB SFS\2 growth is within +10%
  of 1.279 (currently +26.7% to +56%, `docs/sfs2-performance-2026-11-15.md`).
  A 64-extent append keeps per-packet cycles flat, and a random-seek 4 KiB
  read on 64 extents is at or below 1.279.

### Step 30. SFS\2 multi-block metadata read window *(Medium gain)*

- **Evidence:** `NativeAmigaFileSystem.cs:6166` makes a single-sector
  transfer on an SFS\2 miss. The 8-block window at `:6181` is gated on the
  classic DOS type.
- **Fix:** enable the identity-filtered window for SFS\2.
- **Done when:** the storage matrix (`Sfs2`, `A1200Ide`, `Hdd`) shows fewer
  metadata read commands on a directory scan, with no 64 KiB read
  regression.

### Step 31. Classic grouped overwrite and flush gap *(measured release-gate gap)*

- **Evidence** (`docs/sfs-grouped-overwrite-results.md`):
  - First 8 KiB write takes about 154k cycles vs 23.9k for 1.279.
  - Explicit flush takes about 120k vs 14.1k.
  - Fast overwrite takes 537k vs 325k (1.65×).
  - Overwrite issues 17 writes and 4 flushes vs 12 and 1.
- **Fix:**
  - Port the SFS\2 16-byte changed-region mask to the classic
    `SfsSharedImagePool`, so planning, emission and copy-on-write touch only
    dirty regions.
  - Skip the gather copy for single-block home runs.
  - Keep the journal format and barriers unchanged.
- **Done when:** `OriginalHandlerPerformanceTests.ReleaseCandidateStaysOnParWithOriginalHandler`
  and its Chip variant show Fast overwrite ≤ 1.10× 1.279 with no growth
  regression above 0.17%.

### Step 32. Low-gain cleanups

Do these only if profiling shows them:

- 32/32 divisions per FIB and NodeView on 68000
  (`AmigaSmartFileSystemCore.cs:233,605-608`). Done when: per-ExNext cycles
  drop by ≥ 1k on 68000.
- CSUN `IsFree` walks the undo chain (`WriteCore.cs:136-189`; SFS\2 `:68-80`).
  CSUN overwrite runs at 53 KiB/s vs 2,452 KiB/s.
- Write-queue drain permutes singletons (`AmigaFileSystemWriteCombiner.cs:215`).
- Handler size: the classic HUNK is 177 KB and SFS\2 is 238–251 KB, vs
  1.279's 98 KB. Mount retains 126–139 KB at 32 buffers
  (`docs/handler-size-optimization-2026-11-11.md`). Done when:
  `HandlerSizePerformanceTests` shows a smaller HUNK with no gate regression.

---

## Phase 4: usability, tooling and docs

### Step 33. Build identity and profile transparency

- **Evidence:**
  - `-Sfs2` silently switches SFS\0 to unbuffered, ungrouped TRST
    (`CopperFS.Amiga.csproj:22`, `Build-Handler.ps1:52,61`).
  - `$VER` is a fixed `CopperSFS 1.0 (20.11.126)` for every profile
    (`Build-Handler.ps1:187`), and CopperTrim has none (`build/Build-Trim.ps1`).
  - CopperTrim CHECK hard-codes "Automatic trimming is disabled"
    (`tools/CopperSFS.Trim/Program.cs:65`).
  - The SFS-only build rejects SFS\2 media with a generic error
    (`NativeSfs2Bridge.Disabled.cs:12`).
  - An OOM at mount silently drops the owned SFS\2 profile
    (`NativeSfs2Bridge.cs:89`).
- **Fix:**
  - Use the same SFS\0 policy in SFS\2 builds, or document and stamp the
    difference.
  - Build `$VER` from the build date, CPU and profile; stamp the trim tools.
  - Return the auto-trim state and active profile in the trim query record.
  - Give SFS\2 media on an SFS-only build a specific, documented error.
- **Done when:**
  - `Version FILE FULL` output differs per profile.
  - CHECK output is correct for AutoTrim and manual builds, asserted in a
    ROM test.
  - The SFS\2-on-SFS-only case returns the documented error.

### Step 34. Host tools

- **Evidence:**
  - There is no host format CLI, although `FormatCore` exists.
  - The checker only handles clean volumes (`SfsImageChecker.cs:111`) and
    rejects links (`:270`).
  - The checker needs block size and reserved count passed by hand
    (`tools/CopperSFS.Check/Program.cs:6`), and its output is JSON only.
- **Fix:**
  - Add a `CopperSFS.Format` CLI for SFS\0 and SFS\2 images.
  - Add a checker mode that recovers into a copy and then checks, plus
    geometry auto-detection, link support and a human-readable summary.
- **Done when:** the tools exist with in-process deterministic tests, and the
  docs list them along with which original SFS tools stay compatible.

### Step 35. Docs

- **Findings:**
  - `docs/coppersfs-overview.md` contradicts the code: it says there is no
    formatter, that handler source is absent, and that the current release
    is preview.3/preview.4.
  - `docs/compatibility.md` is SFS\0-only ("There is no formatter", `:40`).
    It also says Close is a durability point, which the grouped profile
    defers (`NativeSfsTrstGroup.cs:28-34`).
  - `docs/handler-install.md` is preview.4-era and says the handlers have no
    `$VER`.
  - `docs/manual-trim.md:6,144` is stale.
  - `docs/validation.md` doesn't mention SFS\2 and keeps "Previous …"
    sections.
  - Superseded material: `packaging/v0.1.0-preview.{3,4}.json`, the six
    `kickstart-sfs2-*-2026-11-08.md` reports,
    `release-candidate-pinned-qualification-2026-11-09.md` and
    `docs/history/research-20261024/`.
  - `trst-mainline-integration.md` has a mojibake title and a stale
    CopperStart statement.
  - There is no SFS\2 mount example, and the `DirectReadLimit` fast-path
    requirements are undocumented.
  - The CSUN crash-handoff limitation needs a warning in the handoff docs.
- **Fix:**
  - Delete the overview and the superseded files outright (per user
    preference), first merging any still-current numbers into
    `validation.md`.
  - Rewrite `compatibility.md` and `handler-install.md` for SFS\0 and SFS\2.
  - Turn `validation.md` into a single current table per profile with
    passed and skipped counts per lane.
  - Add `packaging/SFS2.mount.example` (`0x53465302`).
- **Done when:** no "preview" text remains in user docs, SFS\2 is covered,
  no "Previous" headings remain, and a link check passes.

### Step 36. Handoff coverage to 1.279

- **Evidence:** `OriginalTrstRecoveryTests.cs:118` sweeps only SFS\0. No test
  has 1.279 read an SFS\2 volume after a cut during the default in-place
  payload write, a case the README admits can leave a partially overwritten
  file.
- **Fix:** add an SFS\2 per-cut sweep with 1.279 recovery, add the in-place
  cut case, and add SFS cases to `ClassicGroupHandoffTests`.
- **Done when:** these theories exist and pass on the ROM lane, reported
  separately from host results.

---

## Checked and found sound

- Hash function and Latin-1 upper-casing match 1.279.
- Checksum seal arithmetic and bitmap position math.
- B-tree split, root split and prune.
- Rename-into-own-subtree guard; non-empty directory delete refusal.
- TRST commit ordering (journal → flush → TRST/TRFA → flush → home → flush →
  TROK → flush). Two-pass validated, idempotent replay.
- CSUN undo replay. Freed blocks are not reused before commit.
- Bounded arena and write-combiner overflow handling.
- Automatic TRIM gating.
- Lifecycle flushes (Inhibit, Format, ACTION_FLUSH).
- SFS equivalents of the FFS flush-before-root-valid and failed-op
  preflight fixes.
- ACTION_INFO is O(1). Write-queue and metadata-LRU lookups are hashed.

## Not covered by this audit

- `Sfs2MetadataStore.cs` and `SfsSharedImagePool.cs` line by line.
- The full RelocateOverwrite state machine and the TRST
  Continuation/Deferred/Proof files beyond a skim.
- TD64 above 4 GiB, record-lock timer edge cases, and SFS\2 mount-time scans.
- Every 1.279 reference value marked TBD. Those need the Step 1 lane.
