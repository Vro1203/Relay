# Relay roadmap

## 16.4 — FINAL FULL CHECK (partial; NOT READY FOR RELEASE)
- 4A grain audit: the fine sand-like grain remains **BLOCKED**, not corrected. Existing evidence shows `storm.png` and the captured dark-library region both contain fine high-frequency content (asset dark-region high-pass ~1.94 standard deviation; screenshot dark-center high-pass ~1.95), but it does not isolate the exact source between the asset, overlays, or Avalonia/Skia rendering. A temporary Avalonia 11.3.8 Headless/Skia A/B scene was prepared, but it emitted no rendered-frame PNG, so no asset change was justified or applied. No asset, overlay, animation, blur, color, UI or product code was changed. A paired before/after G9 5120x1440 capture and isolated overlay/render test remain required before any modification.
- SMART REPAIR rollback follow-up: run deployment verification inside the install transaction before it is committed, so target-mod verification failures trigger the existing journaled rollback. Ignore unrelated mod-scoped deployment issues when evaluating this targeted repair. Regression tests cover both behaviors.
- `ThunderstoreConnectAdapter` calls the documented `/api/experimental` endpoint; Thunderstore's API schema page says the generated schema is not completely accurate. The docs do not establish public third-party client permission or redistribution rights, so those remain an external release gate.
- Audited the actual published win-x64 dependency graph: all 29 runtime NuGet packages have license metadata, an included license text, and a matching attribution row in the generated notices. The local Inno Setup 6.7.3 license allows commercial use subject to its terms, while the publisher requests a commercial license and says purchase is not strictly required; the compiler's "Non-commercial use only" message still needs clarification. The current mod.io documentation requires user consent before authentication and UGC download, but Relay has no consent flow in its mod.io integration; resolve this before public downloads. Product/artwork rights, Nexus registration, Thunderstore API terms and signing remain unresolved.
- Updated centralized product, assembly, file and informational versions to 16.4.0 and produced an unpublished self-contained Windows x64 test package.
- Debug and Release builds pass without warnings or errors; all 661 tests selected by the shared-host filter passed in each configuration. Three EICAR cases were excluded; these tests are not evidence of independent Defender detection. The current transitive NuGet vulnerability check reported no advisories for all five projects.
- Current follow-up fixes CONNECT timeout retries and holds the per-game operation gate through BAG preflight and switching; focused regression tests cover both.
- Package generation passed version, content, selected local-path/credential-pattern, file-type, and SHA-256 manifest checks. A previous package embedded local PDB paths in three assemblies; packaging now forces a no-symbol rebuild and checks binary content for the current developer paths. These checks do not prove the absence of all private data. The installer and application are unsigned.
- Installed and uninstalled the 16.4.0 installer in a disposable path containing spaces and Polish characters; verified the Start menu shortcut target and that files, shortcut and uninstall registration were removed. Separately launched the Debug app with isolated data and captured the empty main window at 1920×1080, 2560×1440, 3440×1440 and 5120×1440, plus the Add Game modal at 1920×1080; no obvious clipping was visible. This is not clean-image or separate DPI-scale evidence.
- The final 16.4.0 package was installed and its Release app launched with `RELAY_TEST_DATA_ROOT` set to isolated temporary data. The visible window, app-created SQLite database (`integrity_check=ok`, zero FK errors, 35 tables), graceful close, uninstall registration removal and shortcut cleanup were verified. No game/mod was used; this does not certify a clean Windows image.
- A previous packaged application launched directly with an empty isolated data root; its 1080×720 window was visually inspected. Correction: the current Release installer smoke test did not isolate AppData because the environment override exists only in Debug. The app window responded, but the SQLite command checked a file the smoke script created afterward, not the database opened by RELAY; that integrity result is invalid as Release application evidence. A subsequent correct isolated Debug startup confirmed a visible app window, an app-created SQLite database (`integrity_check=ok`, zero foreign-key errors, 35 tables) and graceful shutdown. A metadata-only check found no Relay AppData file modified after Dec 9, but cannot prove no reads occurred. Do not treat the Release installer launch as an isolated-data/database test.
- Fixed silent temporary file/directory cleanup failures in game-backup, mod-library and SMART REPAIR paths; failed SHIELD child-process termination is logged, and malformed persisted SMART REPAIR history is reported rather than silently presented as empty. Mod deletion now preserves its database record if an existing archive cannot be staged. Regressions cover cleanup logging, malformed-history reporting and archive-staging protection. Fixed stale engine-detection cache hits when a game's fingerprint exceeded 500 entries or directory access was incomplete; such inventories now bypass caching and directory metadata participates in invalidation. A synthetic regression reproduces the stale 500-file case.
- STORAGE no longer overwrites an unverified existing game/mod directory manifest or silently chooses among duplicate folder identities. It preserves the mod record when a recorded archive directory cannot be staged, including when its file is missing or inaccessible. Deletion also restores the staged folder when the recorded archive is outside it. The prior staging-failure test did not reach the deletion path; it now verifies staging and the error notification. Recovery-copy pruning is deferred if a game/mod folder is missing a required manifest; isolated filesystem regressions reproduce and cover these cases. This does not certify all recovery or concurrent-operation scenarios.
- WALKI no longer classifies a shared active destination as identical when its current SHA-256 or size cannot be verified against every owner's deployment record. Missing, locked and externally changed files remain Unknown; tests cover same-size changes with preserved timestamps.
- Unreal INI conflict analysis now keeps section names, ignores comments and retains conflicting duplicate entries as Unknown. Synthetic tests cover distinct sections, differing values and ambiguous duplicate keys.
- SMART RECOMMENDATION resolves typed mod identifiers and counts confirmed required direct/transitive dependents. It reports an unavailable graph, suppresses recommendations when active content or graph evidence is stale/incomplete, and never proposes disabling candidates from an unrelated conflict.
- Conflict application rechecks the saved mod and graph snapshot without relying on the short-lived mod cache, rejects unrelated selections and blocks incomplete evidence or unselected active required dependents. It orders selected dependents first and persists operation results. Failure restores completed withdrawals in reverse order and reports incomplete rollback; unresolved uncertain active findings are not reported as verified. One isolated fixture exercises actual file withdrawal, archive preservation, SQLite state and registry cleanup with a simulated conflict graph; rollback is tested with a stub. Immediate service verification covers conflicts only, with dependency/load-order synchronization separate.
- Update conflict handling now blocks a newly confirmed conflict returned by planned WALKI rather than discarding it as a non-warning; existing conflicts do not block and low-confidence findings remain warnings. Hypothetical configurations do not overwrite the persisted CHECK result. A warning explicitly reports that planned WALKI still indexes the existing version rather than staged update content.
- WALKI preview now rolls back its temporary file/resource index and edge refresh, reading both the snapshot and actual activity in the same transaction. An edge involving projected activity is Unknown rather than a confirmed conflict from the real configuration; this does not add full staged-content or BAG resource analysis.
- Staged Unity file preflight uses actual registered deployment paths and verifies source and destination hashes for currently active mods; it also checks registry coverage of supported plan sources. Partial, missing or changed evidence yields a warning, and verified registry snapshots are revalidated before decisions and mutation. Other engines and staged resource coverage remain incomplete.
- WALKI bounds actual reads of indexed GE/UE/UN archive entries and standalone Unity assets/assemblies. Oversized Godot archive resources and Unity standalone assets retain Unknown index evidence instead of disappearing.
- The update preflight also indexes supported GE/UE/UN resources from the staged archive in a rolled-back SQLite transaction, including nested Godot PCK entries up to 16 MiB and Unreal PAK entries up to 32 MiB. Duplicate paths with differing or missing hashes remain Unknown. Relevant current and BAG matches are Unknown warnings only, and the snapshot is rejected if the saved mod list changed. Incomplete layouts and deployment evidence still block release certification.
- The preview heuristically searches bounded UTOC headers for resource paths only when the archive contains a unique same-directory UTOC/UCAS name pair within per-entry limits. Missing, duplicate, incomplete, oversized or unlisted pairs remain Unknown; format and payload verification are not implemented.
- Update preflight now uses the planned dependency graph to block newly confirmed declared incompatibilities between active mods, including incoming declarations and BAG configurations. It compares matching snapshots, verifies the archive and working-content hashes of affected identities, excludes stale or unverified evidence, and rechecks the snapshot and hashes before mutation. This does not resolve staged-file conflict analysis.
- A non-persisted preflight additionally compares actual staged BepInEx/MelonLoader file mappings with verified previous and other mod content, for the current configuration and BAGs. Newly conflicting paths block, previously conflicting or identical files do not; stale content and ambiguous layouts warn. BepInEx DLLs outside its directory, staged resources and other engines remain incomplete; this does not resolve the WALKI release blocker.
- Notification presentation distinguishes missing loaders from version mismatches, avoids suggesting installation for optional or unverified requirements, and distinguishes missing or unreadable backups from verified integrity mismatches.
- Update notifications expose a page only when it matches the current recorded source and official platform identifiers; dependency page actions likewise require matching official URLs. Missing or invalid links no longer produce an unavailable open-page action.
- Planned dependency CHECK now also rejects changes to the graph between reading it and capturing its evaluation snapshot; an isolated regression reproduces that race.
- Five exact-filtered independent Release runs per size measured WALKI medians of 30.53, 35.80, 42.67, 44.01 and 99.60 ms for 0, 10, 100, 1,000 and 10,000 synthetic mods. The 10,000-mod range was 93.52–108.98 ms with 4,943,336 allocated bytes and median process CPU 93.75 ms. The earlier 15.5 result of 49.66 ms was not collected under matched conditions; host load/cache were uncontrolled and no corresponding checkout is available, so performance certification remains open.
- Six further separate-process Release runs on the prior revision measured median refresh times of 1.93, 6.12, 38.10, 9.08 and 63.48 ms for 0, 10, 100, 1,000 and 10,000 synthetic mods, respectively. Test ordering and JIT affect the numbers; cache temperature was not controlled, and the 15.5 revision is not available as a separate commit for a matched rerun.
- Live Defender/EICAR and AMTSO, real game/mod operations, clean-Windows installation, upgrade/interruption recovery, separate DPI-scale and broader populated UI testing, and full source security/licensing reviews remain incomplete. See `distribution\KNOWN-LIMITATIONS.txt`.
- Release gate: NOT READY. The current evidence does not meet the requirements for public distribution; no 17.0 work or publication was started.

## 16.3 — RELEASE PREPARATION (in progress; unpublished and not release-certified)
- Centralized the product, assembly, file and informational versions at 16.3.0; the UI, diagnostics and CONNECT request identity use the compiled metadata.
- Added versioned diagnostic records and independent SQLite Backup API copies before first-time schema migration of `relay.db` and `Shield\shield.db`. Backups are integrity-checked and stored under the existing AppData BACKUP tree.
- Added a self-contained win-x64 Release packaging script and per-user Inno Setup configuration. Trimming and Native AOT are disabled; the installer does not remove AppData or game files and warns that active mods are not automatically disabled on uninstall.
- Added dependency license attribution generation and distribution instructions. Public redistribution remains blocked pending product/logo artwork rights, Relay publisher/license details, Nexus Mods application registration, and confirmation of current platform terms.
- A local per-user install/update/uninstall/reinstall smoke test passed on the current Windows host, including a path with spaces and Polish characters and isolated AppData preservation. No clean Windows image or real game/mod workflows were available. Final artifact checks pass, but 16.3 is not certified or ready for public distribution.

## 16.2 — SYSTEM POLISH (partial; not release-certified)
- Fixed startup recovery fail-open behavior: Safe Scan recovery errors and unresolved sessions now keep file-changing operations gated, and a pending session for a running game is reported and deferred.
- Added configuration restoration under an already-held per-game operation for SMART REPAIR rollback. Failed restoration is now retained in the repair failure details instead of being silently ignored.
- Background Verification no longer refreshes the persistent WALKI file/conflict index or saves WALKI CHECK results. Conflict reconciliation is deferred to foreground CHECK and supported mod operations rather than claiming background-only evidence is current.
- Failed manual replacement after importing a newer archive restores the staged archive and temporary mod record. The preserved archive is not auto-activated after the update attempt fails.
- Validation: Debug and Release builds succeed with zero warnings/errors; full automated suites pass 549/549 in each configuration. No isolated real Cult of the Lamb game-operation run or current 15.5 comparative performance measurement was performed. The wider SHIELD, CONNECT, STORAGE, BAG, repair, diagnostics, notification, and engine audit remains incomplete; 16.2 is not certified complete.

## 15.5 — PERFORMANCE FULL CHECK (audit partial; performance certification open)
- Fixed the startup write-operation gate: Relay now waits for Safe Scan and interrupted install/update recovery before allowing file-changing operations. FAST INSTALL, CHECK, SCAN, SORT, deployment recovery, SMART REPAIR, BAG switching and direct update/restore actions remain blocked while startup recovery is pending; a failed/uncertain rollback keeps the gate closed. Added delayed-recovery and failed-rollback regressions.
- Debug and Release full suites pass 541/541 each, excluding only the existing test that scans `%USERPROFILE%\Downloads\RELAY_SHIELD_Test_04.zip`; it was excluded to avoid interacting with user Downloads. Debug and Release builds both succeed with zero warnings/errors.
- SQLite initialization was repeated on an isolated database; `integrity_check` returned `ok` and `foreign_key_check` returned no rows. Existing isolated migration coverage remains in the suite.
- Fixed the 10,000-mod WALKI test fixture to seed rows in one SQLite transaction instead of 10,000 individual repository transactions. Three Release runs measured `RefreshAsync` medians (min–max): 0 mods 1.22 ms (1.20–1.28), 10 mods 4.50 ms (3.98–4.68), 100 mods 28.31 ms (27.79–28.41), 1,000 mods 6.25 ms (5.98–6.66), 10,000 mods 49.66 ms (48.80–50.52). 10,000-mod refresh allocated 4,941,152 bytes; these are synthetic isolated measurements, and process CPU sampling was too coarse for small cases.
- No trustworthy pre-15.4 operation baseline exists; do not claim percentage improvements. Three real COTL archives were present and SHA-256 hashed, but a real install/activation/update/BAG/repair workflow was not run. The remaining requested COTL packages and a safe isolated game installation were unavailable.
- Live startup/idle CPU-RAM, GPU/frame timing at requested resolutions, long-duration leak/stress tests, real API latency/counts, full mod-operation timings, and full real COTL installation/regression checks remain unmeasured. 15.x is not certified complete; these open environment-dependent checks also limit the current partial 16.2 audit.

## 15.4 — ENGINE & UI OPTIMIZATION (implementation complete; live UI baseline incomplete)
- Moved STORAGE migration and full backup-folder preparation out of the first visible startup path. Existing startup recovery and Background Verification remain protected and asynchronous.
- Added virtualizing panels for mod/BAG lists, incremental mod-search collection updates and bounded SMART REPAIR plan caching.
- Added a 10-minute clean-only SHIELD scan cache invalidated by hash, size and write timestamp; threats/inconclusive results are never reused.
- Preserved all existing notification components, animation settings and button layout. Startup logo and artificial startup delay remain removed.
- Focused UI/engine/diagnostic regression passes 128/128; live startup, GPU, 5120x1440 and 10,000-card frame measurements remain environment-dependent.
- Final validation: Debug and Release builds are clean. Focused 15.4 UI/engine tests pass 128/128. Full Debug and Release suites pass 539/540; the only failure is the existing external Downloads SHIELD archive test returning CLEAN instead of THREAT_FOUND.
- 15.5 follow-up is documented above; the full performance certification remains open.
## 15.3 — CORE OPTIMIZATION (in implementation)
- Measured baseline before this stage: Release build about 7.7 s; 32 focused diagnostics/repair tests about 65 s.
- Final validation: Debug and Release builds are clean; focused optimization tests pass 21/21. Full Debug and Release suites pass 538/539, with only the external Downloads SHIELD fixture mismatch unchanged. A cache invalidation regression found by the full suite was fixed and the focused busy-game test then passed.
- Added bounded 2-second mod-list cache with invalidation on mod upsert/delete and identical-record write suppression.
- Added bounded size/write-timestamp SHA-256 cache for STORAGE comparisons.
- Enabled SQLite WAL, 5-second busy timeout and connection wait limits, plus game/deployment/install/SHIELD/repair indexes.
- Added synthetic 1,000-mod cache test and EXPLAIN QUERY PLAN coverage for game/mod reads.
- No UI optimization, broad API work or 15.4 engine/UI work is included.

## 15.2 — DIAGNOSTICS FULL CHECK (in progress)
- Audited stale-plan and repair-result boundaries: active diagnostics are rechecked, stale/mismatched events block apply, recovery copies are reverified and diagnostic events resolve only after verified success.
- Unknown missing/corrupt evidence no longer creates an automatic repair plan. Archive rollback uses a hash-verified temporary copy and no longer relies on a UI success message.
- Real controlled data: Cult of the Lamb storage contains COTL API and BepInEx 5.4.2101/5.4.23.6 archives with recorded SHA-256 values. Defender archive scans completed with exit code 0; no game/mod code or executable was run.
- Final validation: Debug and Release builds are clean; focused DIAGNOSTICS/SMART REPAIR/notification tests pass 32/32. Full Debug and Release suites pass 535/536, with the same external Downloads SHIELD fixture returning CLEAN instead of THREAT_FOUND.
- Real Cult of the Lamb `output_log.txt` is stale, 173 days old under the 30-day policy, and no current BepInEx/MelonLoader log was found. GE/UE live fixtures remain environment-dependent.
- Performance baseline captured focused diagnostics/repair tests at about 65 s and a Release build at about 7.7 s in this environment. Full UI startup/idle CPU/RAM, disk SQLite/API and operation baselines remain incomplete.
- SMART REPAIR does not yet provide real end-to-end loader/dependency/conflict/BAG repair fixtures; those remain conservative manual recommendations. No 15.3 optimization work is started.

## 15.1 — SMART REPAIR (foundation complete; full UI and recovery scenarios pending)
- Added a shared repair-plan/result model and persistent `SmartRepairHistory` for confirmed archive/deployment problems, manual recommendations and blocked operations.
- Added DI registration, existing-notification-panel action integration and NAPRAW/NIC NIE RÓB action surface. NAPRAW requires a ready plan and all existing running-game and operation gates.
- Implemented verified STORAGE recovery planning and SHIELD/installation/deployment revalidation for active mod archive recovery. Existing configuration snapshots and archive backups are used on the rollback path.
- Unknown causes, loader-only uncertainty, unavailable recovery copies and unsupported conflict actions remain manual. Relay never downloads or automatically installs missing dependencies or mods.
- Focused tests cover unknown causes, missing verified copies, running-game blocking and repair-history persistence.
- End-to-end hardlink, loader, BAG, conflict, backup-missing and process-crash rollback fixtures remain environment-dependent and are not claimed as complete.

## 15.0 — DIAGNOSTICS (implementation; final regression validation pending)
- Added persistent, deduplicated diagnostic events, evidence/confidence/recovery model, notification presentation through the existing panel, and bounded incremental read-only game-log analysis.
- Added performance samples for startup, Background Verification, SHIELD, MECHANIZM, WALKI, CONNECT, UPDATE CENTER, FAST INSTALL and storage/deployment. Captured elapsed time, process CPU/working set and available API/read/lock data; unsupported metrics remain nullable. No optimization claims are made from missing baselines.
- Candidate logs cover Godot/Godot Mod Loader, Unity Player.log and legacy output_log.txt, BepInEx, MelonLoader, Unreal logs and recent crash reports. Diagnostics do not execute code, launch games, alter files or perform automatic repairs.
- Focused diagnostic tests pass (including bounded/stale logs, evidence correlation, secret redaction, incremental cursors and performance persistence); a legacy Unity output_log regression test was added and is pending validation.
- Real Cult of the Lamb evidence: the installed game's output_log.txt exists (1,590 bytes, 29 lines), but its last-write time is 2026-06-20, 173 days old at inspection. The safe 30-day policy skips it. Two old Unity fallback-handler lines mention unresolved runtime library candidates; they were not treated as fresh game/mod failure evidence. No recent Player.log, game crash report or loader log was found. Other engines/loaders were covered by simulated isolated fixtures, not claimed as real-game runs.
- Diagnostic/performance results are observational only; lock wait, API counts and disk I/O are recorded only where measured. Full regression, final Debug/Release and performance impact validation are pending; no SMART REPAIR or performance optimization is included.

## Fast-install import follow-up (validation incomplete)
- Standard imports reuse the clean extracted tree as `_work` only after a post-scan SHA-256 match; batch imports save all selected archives before activation preflight. Existing SHIELD, dependency, conflict, backup, deployment and rollback protections remain in force.
- 474/474 automated tests pass when excluding the machine-specific Downloads/EICAR fixture. That fixture currently scans as `CLEAN` despite expecting EICAR. Debug and Release builds pass with zero warnings/errors. Defender is installed; comparable pre-change end-to-end timings, per-stage measurements and resource usage were not captured, so optimization results are limited to verified scan/extraction reuse rather than a claimed measured speedup.

## 14.9.2 — critical operation/background/CONNECT hotfix
- Hide dependency and update notifications for a source mod only while fresh, complete official evidence confirms a different game; retain stored findings and the game-mismatch warning. Background synchronization uses cached evidence without network access.
- Diagnosed actual logs and a read-only SQLite backup: Subnautica 2 had an old persisted SORT snapshot. Stale evidence now preserves existing findings and logs a deferred reconciliation, rather than producing a misleading analyzer/game/global failure.
- Added cancellable per-game background read leases with user-operation priority, retained exclusive writer guards, and made configuration snapshot acquisition atomic. Background dependency failures are reported independently per game with real diagnostics.
- Removed remote dependency enrichment from the blocked/completed operation's gate lifetime. Lookup generations reject obsolete results and prevent an older task from clearing a newer pending indicator.
- Validated the user's ReservedFlashlightSlot 1.5.3 archive, including its empty project URL, against exact official historical-version/manifest evidence; JSONLoader 0.1.1 dependency lookup and wrong-game installer rejection also pass in isolated directories. Both dependency pages return HTTP 200.
- A real isolated Avalonia window, current archive/work SHIELD scans, blocked activation, two repeated CHECKs, game/dependency card reasons and UI Automation invocation of the ReservedItemSlotCore page button were exercised. The default Firefox reached the correct official page; this is not a gameplay or interrupted-deployment recovery test.
- Debug and Release builds have zero warnings/errors; both full test runs pass 463/464. The remaining pre-existing SHIELD test assumes an external Downloads archive contains EICAR; read-only inspection found two entries and neither has the marker. No scan expectations, Defender settings or original user files were changed. No 15.x work was started.

## 14.9.1 — CONNECT & dependency hotfix
- Corrected standard Thunderstore manifests, the blocked-activation notification path, in-place asynchronous enrichment and exact page-command binding. Preserve plugin/package distinctions, all requirement evidence and real API failures; no automatic dependency installation.
- Verify official game associations independently of engine/loader, conservatively block confirmed wrong-game deployment and exclude known wrong-game dependency suggestions. Manifest-derived package aliases require exact official version evidence, retain durable IDs and are included in graph/CHECK snapshots.
- Real source-archive/API validation covers the two requested mod examples and wrong-game rejection in isolated game folders. Actual gameplay, manual GUI clicks and manual installation of the missing real dependencies are not claimed as tested. The separate 14.9 update-preflight/WALKI audit remains open.

## Relay Fusion and BAG switching
- Removed the blocking black startup animation; Relay opens directly while initialization runs asynchronously and reports failures. Added direct BAG card switching with existing safety checks and notification feedback.
- BAG switches refresh the displayed mod states without routine success notifications; identical unread warnings are deduplicated. A missing original configuration prevents deactivation instead of clearing the active marker.

## 14.9 — FULL CHECK (in progress)
- Fixed dependency and manual-update link validation to require matching platform identifiers, rejected spoofed source domains, and stopped stale dependency lookup results from exposing confirmed links. Manual archives require a fresh confirmed exact source; mod.io slug-to-ID associations without evidence remain unavailable.
- Update preparation pins the selected archive against writes and checks the stored copy against the SHIELD scan hash; end-to-end update safety remains unverified.
- mod.io downloads now require a freshly confirmed file version; incomplete numeric version components are not filled with invented zeroes. Simulated interrupted downloads and checksum mismatches leave no destination or partial file.
- Update dependency protection now treats a new confirmed game-version mismatch as a blocker; unknown or inferred evidence is not promoted to confirmed.
- Rollback reports a rejected CONNECT source restore and preserves both working directories if the new deployment cannot be withdrawn. It checks staged work content and directory structure before removing it during rollback. These isolated rollback tests do not establish end-to-end update recovery.
- Recovery no longer deletes an existing work directory whose contents differ from the old verified snapshot. Until the new version's work content can also be verified, this deliberately blocks some otherwise legitimate restores to avoid discarding user changes.
- Planned dependency CHECK and SORT now evaluate replacement identities and declarations against a non-persisted graph while validating the unchanged persisted snapshot. WALKI still reads the persisted conflict index instead of indexing the staged update content, so update conflict preflight remains incomplete and the full audit stays open.
- Direct `MpCmdRun` scans in this environment reported no threats for an EICAR ZIP and the official 68-byte EICAR file (verified by MD5). Relay's local signature fallback detected the sample, but this is not evidence that Defender detected it.
- Automated regression passes 415/415 tests in both Debug and Release with clean builds. This does not establish completion of the 14.x audit.
- Fixed three integration findings: modern Nexus dependency URLs, URL-only Manual source identifier normalization and stale update notification refresh after restore/startup recovery.
- Synthetic 0/10/100/1000/10000-mod conflict scalability tests pass. The isolated EICAR archive test passed with Defender enabled and its scanner available, but Relay's local test-signature recognition means this alone does not prove a Defender detection. The desktop application also starts successfully for startup smoke validation.
- Real public Thunderstore package/version and official archive download succeeded; Defender found no threats and recorded the SHA-256 of the downloaded archive.
- Nexus Mods and mod.io live reads cannot run because their Relay Credential Manager targets are absent. Real platform update installation, browser UI clicks and process-crash/PC-restart recovery remain unexecuted.
- No 15.x optimization or implementation was started.

## 14.8 — SMART DEPENDENCY FINDER (complete)
- Adds read-only CONNECT lookup for missing direct and transitive dependency targets found by MECHANIZM/Dependency Graph.
- Distinguishes Confirmed, Potential, unavailable and connection/API-failure outcomes. Official links are exposed only for HTTPS-confirmed platform sources with exact URL identifiers.
- Groups missing dependencies for an active source mod in the existing dependency notification and shows platform, author, release date, required/compatible version and per-result open-site action.
- `NIC NIE RÓB` closes details without changing mods or dependencies. No dependency downloads or installs are automatic.
- Automated focused tests cover confirmed sources, suspicious URLs and lookup failures. Live Nexus/Thunderstore/mod.io searches and GE/UE/UN dependency fixtures remain environment-dependent.

## 14.7 — SYSTEM INTEGRATION (complete)
- Synchronizes CONNECT, update results, notifications, dependency CHECK, WALKI conflicts and compatibility after mod add/remove/update, source/version changes, restore, BAG switching and external file changes.
- Reuses update-safe invalidation, 60-minute source/update scheduling, offline retry cooldown and existing game-operation gates. Background Verification remains read-only and skips busy/running games and pending Safe Scan recovery.
- Removes stale update notifications after successful resolution and refreshes Virus Scan/Mod Compatibility from the restored or updated mod state without changing SHIELD or compatibility semantics.
- Adds manual previous-version restore to the existing mod card menu. Restore is shown only after SHA-256 backup verification and is restricted to a real completed update transaction.
- Validation includes 348/348 automated Debug tests, 4 focused restore tests and clean Debug/Release builds. Live Defender/EICAR, authorized platform downloads and process-crash recovery remain environment-dependent.

## 14.6 — UPDATE PROTECTION (complete)
- Adds a persistent SQLite update transaction journal and independently copied, SHA-256-verified previous archive/work-directory backups under the existing per-user Backups directory. Saves the existing mod-configuration snapshot and records the original mod/source and BAG snapshots without editing saved BAG contents.
- Evaluates planned dependency, conflict and load-order evidence for the game and BAGs before withdrawal; newly confirmed blocking failures stop the update, while potential/uncertain findings are surfaced through existing progress and notification surfaces.
- Reuses the existing per-file deployment transaction and rollback, and recovers pending update journals after Safe Scan/installation recovery and before Background Verification.

## 14.5 — SMART UPDATE (complete)
- Enables the existing update notification's Dynamic Push `AKTUALIZUJ` action. It revalidates the notification, confirmed/manual source, game state and exact remote file/version before applying an update.
- Downloads only through the official platform adapters. If platform access requires a browser download, opens the validated official mod page and accepts one user-selected archive only after SHIELD and exact CONNECT identity/file/version validation.
- Scans the new archive and extracted content with Microsoft Defender; only the new version's own successful scans can show the R SHIELD verified state. Persists those results separately from prior-version evidence.
- Preserves the existing Relay mod ID, source, BAG membership and active/disabled state. Active replacements use existing BACKUP, FILE REGISTRY, transactional deployment, dependency CHECK, WALKI and rollback paths; modified/unverified existing deployments, running games and pending Safe Scan recovery block updates.
- Shows the source, release date (or unknown), installed/available versions, original platform changelog, R SHIELD status and actual download progress in the existing notification panel. `NIC NIE RÓB` leaves the installed version unchanged.
- Validation: 39/39 CONNECT/download tests, 2/2 focused update-preflight tests, and 346/346 full-suite tests passed. Debug and Release solution builds completed with 0 warnings and 0 errors. No live platform update/download tests were run; credentials and suitable authorized archives were not available.

## 14.4 — UPDATE DETECTION (complete)
- Reuses the existing CONNECT adapters to refresh only Confirmed or Manual sources; checks run asynchronously for all saved mods, including disabled ones, when prior results are stale and at most once per 60 minutes. A newly confirmed source becomes eligible for a check through the existing background verification flow.
- Persists per-game/per-mod status, installed and available versions, file ID, update date, changelog, URL, compatibility evidence and last successful verification in `relay.db`. Mod/source changes invalidate the saved result.
- Distinguishes UpToDate, UpdateAvailable, Unknown, Incompatible, Unavailable and CheckFailed. API/offline failures never become UpToDate; stale update notifications remain visible until a successful recheck resolves them.
- Uses conservative stable-version comparison, exact installed Nexus file/variant matching, Windows-targeted mod.io approval states and explicit loader dependency evidence. Unknown platform statuses, prereleases, incomplete variant evidence and ambiguous candidates are not recommended.
- Shows available updates in a dedicated card inside the existing bell panel with source, version comparison and changelog. Dynamic Push `AKTUALIZUJ` is intentionally disabled until update installation is implemented; `NIC NIE RÓB` returns to the list and keeps the finding. No separate panel, update download/install, mod activity change or UPDATE CENTER.
- Validation: 42 targeted CONNECT/update tests and 338 full-suite tests passed; Debug and Release solution builds completed with 0 warnings and 0 errors. No live update checks were performed against real platform credentials or user archives; those platform outcomes remain unverified.

## 14.2 — SMART DETECTION (complete)
- Runs CONNECT asynchronously after a mod passes the existing SHIELD import flow and is persisted; network failures cannot block or roll back the completed import.
- When a user opens a game's mod library, queues eligible pre-existing mods once per app session; Manual and already Confirmed sources are skipped. No startup or Background Verification lookup.
- Uses the current IDENTITY CORE snapshot, exact platform IDs/URLs and manifest data. Nexus prioritizes the current original-archive MD5 and confirms only when game, mod, unique file ID and file version are verified. Thunderstore requires exact package and game-community evidence; mod.io verifies exact game/mod IDs and uses API-published archive checksums when available.
- Persists only one unambiguous, fresh Confirmed source. Multiple candidates/platforms remain Potential; existing Manual or conflicting Confirmed records are preserved. Installed version evidence remains separate from remote available versions.
- Ignores stale archive identity, does not identify by display/archive name, and keeps Unknown when API/authentication/network evidence is unavailable. No bulk CONNECT during Background Verification, no UI, downloads or UPDATE CENTER.
- Validation: 27 targeted CONNECT/import/legacy-detection tests passed. Repository contains no real platform archive fixtures; mod archives were not downloaded for tests. Live 14.2 archive identification was therefore not performed. mod.io live archive validation also requires an authorized key and exact IDs.

## 14.1 — CONNECT Platform Connection (complete)
- Replaces the 14.0 offline stubs with isolated read-only Nexus Mods GraphQL v2, Thunderstore API and game-scoped mod.io adapters behind the common CONNECT contract.
- Nexus supports exact IDs, streaming MD5 of the original archive, `fileHash`/bounded `fileHashes`, game/mod/file/version metadata and changelogs. MD5 remains identification-only and does not replace SHA-256 or SHIELD.
- Thunderstore queries exact namespace/package/community and version/changelog endpoints; unavailable or denied history is returned as explicitly partial, never inferred.
- mod.io uses exact numeric IDs and requires Windows-vault API credentials. API keys are never persisted or included in diagnostics. Nexus sends `Application-Name: Relay` and the compiled RELAY version.
- Adds bounded asynchronous HTTP, cancellation, timeout, response-size limits, transient retries, `Retry-After` handling, response caching, explicit stale/offline states and safe SQLite persistence for descriptions, files, versions, dependencies and changelogs. Manual source links remain protected.
- 14.1 adapters did not initiate import or Background Verification lookups; automatic post-SHIELD import detection was added in 14.2. No UI, downloads, UPDATE CENTER or automatic update operation is added.
- Validation: 18 targeted CONNECT tests; actual Nexus GraphQL schema/hash and exact Thunderstore package/version/changelog requests succeeded. Thunderstore's experimental community-history endpoint returned HTTP 403 and is reported as partial. mod.io live requests were not run because no API credential and exact user-selected mod IDs were available.

## 14.0 — CONNECT Core (complete)
- Adds a shared, per-mod source record linked to the existing Relay mod and game IDs, reusing IDENTITY CORE fields and provenance rather than duplicating identity analysis.
- Persists platform IDs, package metadata, installed version, source URL, recognition method, evidence, Confirmed/Potential/Unknown/Manual state and last-verified timestamp in `relay.db`.
- Synchronizes records transactionally with mod upserts, keeps manual links through version refresh, and backfills legacy mods without changing their IDs.
- Provides isolated Nexus Mods, Thunderstore and mod.io adapters with common operation statuses for authentication, rate limiting, offline and connection errors, plus a short-lived credential-provider contract for a future secure vault. Adapters perform no network calls and no credentials are stored in this stage.
- Exposes existing identity and archive information as future SMART DETECTION input. Source matching never uses display-name similarity; no UI, downloads, UPDATE CENTER or Background Verification source checks are added.
- Validation: CONNECT tests 6/6; full regression suite 298/298; Debug and Release solution builds succeeded with 0 warnings and 0 errors.

## 13.5 — BAGS Full Check (complete)
- Audited BAGS Core, Creator, Creator Fix, Switch, Protection and System Integration.
- Fixed atomic BAG marker/original-snapshot state persistence and target-state load-order evaluation.
- Updated UI confirmation regressions and verified three-BAG switching, activation/deactivation, persistence and protection tests.
- Full automated suite: 292/292; Debug and Release builds complete without warnings or errors.
- Remaining E2E-only work requires a running Windows desktop and real installed Windows Defender/test data; no real game/mod data was used.

## 13.4 — BAGS System Integration (complete)
- Synchronizes BAG card state after mod add/remove/version/activity changes, SHIELD results, dependency/conflict findings and restore/BAG operations.
- Extends read-only Background Verification with per-BAG missing, changed and active-mismatch checks and BAG-specific deduplicated notification messages.
- Reuses existing CHECK, SCAN and compatibility refresh paths after BAG switching; BAG records do not participate in mod percentages or Engine rings.
- Prevents UI refresh loops and preserves read-only/background safety without starting CONNECT or changing saved BAG content automatically.

## 13.3 — BAGS Protection (complete)
- Preflights the complete target BAG configuration before activation or switching.
- Checks availability and archive integrity, saved/current versions, SHIELD cleanliness, planned dependencies, conflicts, load order and compatibility.
- Blocks confirmed missing, changed, unsafe, dependency, conflict or compatibility evidence and presents bag/mod/recommended-action details in the existing confirmation and notification surfaces.
- Potential conflicts remain warnings; cancellation changes no mod or BAG state, and failed apply/restore uses the existing rollback and original-snapshot recovery.

## 13.2 — BAGS Switch (complete)
- Activates, deactivates and switches named BAG configurations through central confirmations.
- Saves the active BAG and original configuration snapshot separately per game and restores the original configuration after the last BAG is deactivated.
- Uses the existing Mod Configuration, SHIELD, dependency, deployment, backup, restore and rollback protections; switches only when the real operation is successful and reports rollback failures.
- Blocks repeated switching while the operation is running, blocks switching while a game or modifying operation is active, detects manual activity mismatches and prevents editing/deleting an active BAG without safe deactivation.

## 13.1.1 — BAGS Creator Fix
- Reports validation and persistence errors in the creator, updates cards immediately after saving, and saves edited names and selections together.
- Preserves removed entries during editing and evaluates changed-version evidence independently for each BAG.

## 13.1 — BAGS Creator (complete)
- Adds a + BAG action beside DODAJ, a central BAG create/edit modal and BAG cards at the top of the mod library.
- Uses existing Liquid Glass, Dynamic Push, game-card menu and mod-state check/cross indicators.
- BAG choices are saved without changing real mod activity; settings and deletion use the existing modal/menu patterns.

## 13.0 — BAGS Core (complete)
- Persists multiple named mod configurations per game in the existing SQLite database.
- Stores mod IDs, saved names and versions, active-state choices, archive hashes and predicted load order without copying mod archives.
- Supports create, edit, rename, delete and one active BAG marker per game.
- Detects missing, removed and updated mod entries while preserving shared mod membership across BAGs.
- Adds no BAG UI, no configuration switching and no changes to current mod activity.

## 0.1 — Foundation (complete)
- Modular .NET 10 solution with Avalonia MVVM shell.
- Core models, settings persistence, SQLite initialization, per-user AppData paths, logging, error handling, dependency injection, and asynchronous task execution.
- Initial automated tests and project documentation.

## 0.2 — Interface & Navigation (complete)
- Orange-and-black Liquid Glass-inspired interface with local original game-card icons.
- Shared hover Navi, QuickNav with one-step UI history, modal previews, and configurable settings.
- Global Relay Engine dial with state colors, hover halo, finish animation, and a clearly identified double-click demonstration.

## 0.3 — Game Library Engine (complete)
- Persistent SQLite game library and non-destructive schema migration.
- User-driven folder/EXE detection with executable metadata and Steam, Epic Games, and GOG manifests.
- Locally stored executable, game-folder, and Steam artwork; custom PNG/JPG/ICO icon selection.
- Game editing, duplicate-path rejection, location warnings, folder opening, and confirmed removal of the Relay record only.
- Actual Relay Engine status for detection, validation, icon acquisition, and database saves.
- Refined game options menu, focused-card blur, drag-and-drop game path selection, and file-location settings.

## 0.3.1 — Interface Overhaul & Smart Catalog (complete)
- Added live Steam name search with debounce, cancellation, query and artwork caching, catalog artwork and available release years in suggestions, and manual-entry fallback.
- Selecting a Steam result attempts to locate its installation from the default Steam library and additional libraries; folder-only import remains supported.
- Refined the responsive library, add-game modal, suggestion selection styling, game-options popup placement, and Navi/Relay Engine visual treatments.
- Verified build, automated tests, and the running add-game catalog flow at the available desktop size. DPI, ultrawide ratios, and all popup/halo combinations were not exhaustively visually verified.
- Catalog search and catalog-ID-based installation lookup are Steam-specific; existing user-selected path detection retains supported local Steam/Epic/GOG manifest handling. Epic/GOG catalog integration and expanded visual/device QA remain future work.

## 0.3.5 — GlassUI (in progress)
- UE mod library: import archives, store originals under `%LOCALAPPDATA%\Relay`, detect PAK/IoStore/SIG, copy supported files with backups and persist statuses.
- Animated ambient lighting, labeled glass Navi, larger Engine hover halo, card spacing/highlight, cached Steam header artwork, and horizontal settings categories.
- Cached Steam Library Hero artwork and official screenshot fallback in the mod library, without replacing game icons or modifying game installations.
- Per-game Virus Scan results in the mod library; Mod Compatibility remains a decorative preview.
- UE CP 1.0: temporary read-only Unreal Engine scoring from nested game folders, with UE/NK card badges and SQLite persistence.
- Existing animation, halo, push and shadow switches are retained; Steam banners do not change game files or replace user icons.
- Game icon and location changes are available in the editor, reached from the simplified game options menu.
- Remaining: complete the settings controls illustrated in the reference, independently blurred glass surfaces where supported, and broader visual QA across DPI and aspect ratios.

## 5.0 — Godot Engine Detection (complete)
- Independent UE/GE scoring, Godot 3.x/4.x signatures, validated PCK and embedded-PCK detection, ignored mod/backup/tool folders, cache and ambiguous Deep Scan handling.
- GE cards expose the engine tag and open the GE mod library.

## 5.1 — Godot Modding (complete)
- Godot 3.x/4.x profiles, PCK and ZIP/RAR/7Z import, `mods-unpacked`/`manifest.json` detection and Godot Mod Loader warnings.
- Reversible enable/disable actions, backups and SQLite statuses share the same mod-library flow as Unreal Engine.

## 6.0 — Unreal EXE Scan (complete)
- EXE Finder and EXE Scan 1.0 replace file/folder guessing as the primary Unreal detection path.
- PE validation, prioritized candidates, ASCII/UTF-16 signatures and cached executable locations are verified; the existing UE fallback remains available.

## 6.1 — Godot EXE Scan (complete)
- Godot 3.x/4.x EXE scanning uses the shared EXE Finder first, verifies embedded PCK data and PE sections, and preserves fallback file/folder detection.
- Cache entries invalidate with detection rule and installation-file changes; UE detection remains independent.

## 10.0 — Unity Engine Detection (complete)
- Independent Unity EXE and fallback scoring detects Mono/IL2CPP, PE x86/x64 architecture and Unity versions.
- UN cards open the mod-library flow and use Managed/IL2CPP targets without launching games or guessing installation paths.

## 10.1 — Managed Unity Mod Loaders (complete)
- Detects BepInEx 5/6 and MelonLoader within the selected game installation; inspects archive layout, DLL metadata, loader references, runtime and PE architecture without loading or executing analyzed files.
- Selects official GitHub releases for the detected Unity runtime and architecture, caches verified assets under `%APPDATA%\Relay\Loaders`, and requires user confirmation before installation.
- Requires a separate confirmation listing exact conflicting files before replacement; deploys through SHIELD, verified BACKUP, transaction journal, FILE REGISTRY, ROLLBACK, Safe Scan recovery and CHECK.
- Blocks simultaneous loaders unless explicitly supported; no automatic game-path guessing, arbitrary executable launch or unsupported Unity-version compatibility claims.

## 11.0 — Mod Identity Core (complete)
- Persists identity snapshots in the existing `relay.db` while retaining each existing Relay mod ID and safely migrating legacy rows.
- Recognizes Godot and Thunderstore manifests, Unreal `.uplugin` descriptors, and Unity BepInEx/MelonLoader plugin metadata with static PE/assembly inspection.
- Separates package identity from contained plugin IDs; stores confidence, provenance, game/engine/loader/runtime, content and archive SHA-256, and supported-game metadata without treating hashes as permanent IDs.
- Refreshes stale identity during import, content-change scanning and CHECK; Background Verification reports stale identities without analyzing or modifying them.
- Adds no dependency resolution, load ordering, conflict analysis or identity UI.

## 11.1 — Godot Dependency Declarations (complete)
- Reads Godot 3.x/4.x and Thunderstore `manifest.json` declarations from working folders and supported archives without modifying or executing their contents.
- Stores required, optional, load-before, incompatibility, game-version and loader-version declarations with source provenance and package/mod IDs kept distinct.
- Distinguishes empty, missing and failed manifest analysis; reports duplicate, conflicting and self-referential declarations and refreshes stale snapshots through existing identity analysis.
- Does not resolve dependencies, download or block mods, build a dependency graph, change load order or add UI.

## 11.3 — Unity Dependency Declarations (complete)
- Statically reads BepInEx 5/6 and MelonLoader attributes from Unity plugin assemblies and reuses the Thunderstore package dependency parser.
- Stores declared dependency, incompatibility, game/runtime/platform/process and loader constraints with source, confidence, target kind and original version semantics.
- Filters framework, Unity/game and package-local assembly references; inferred library references are not treated as mod identities.
- Refreshes through existing identity analysis and adds no dependency resolution, downloads, blocking, dependency graph, load-order changes or UI.

## 11.4 — Dependency Graph (complete)
- Materializes each mod's declarations in a per-source SQLite registry, synchronized transactionally with its existing identity snapshot and backfilled during additive startup migration.
- Resolves only unique typed identifiers, coalesces shared dependencies, and retains missing, unknown and ambiguous targets as unresolved nodes with source/version/hash/timestamp provenance.
- Provides direct and transitive dependency/dependent queries, distinguishes library presence from active installation, and detects dependency cycles iteratively.
- Replaces only changed source declarations and keeps incoming declarations when a target mod is removed; does not resolve versions, block activation, download dependencies, change load order or add UI.

## 11.5 — Dependency CHECK (complete)
- Extends the existing CHECK after identity refresh and its active deployment verification, evaluating direct and transitive dependencies for every mod in the selected game.
- Persists per-game/per-mod outcomes transactionally, including target, status, version evidence, declaration provenance, source hash, analysis time and cycle membership; mod/game updates invalidate saved results.
- Reports missing, disabled, version-mismatched, optional-missing, unknown, ambiguous and declared-incompatibility outcomes without changing activation or load order. Cycles are recorded but are not errors by themselves.
- Uses the existing deployment verifier to require active, verified targets; only active source mods receive deduplicated dependency notifications. Background Verification remains read-only and no UI is added.
- Version semantics that cannot be evaluated safely remain Unknown. Unreal identity analysis currently emits no dependency declarations, so UE dependency checks remain Unknown until a UE dependency parser is implemented.
- Audit fixes distinguish analysis uncertainty from required dependencies, recheck persisted result freshness, guard CHECK against concurrent database changes and inspect supported manually installed Unity loaders. Pending Safe Scan recovery prevents CHECK from altering deployments.

## 11.5.1 — Dependency Notifications (complete)
- Persists deduplicated per-game/mod findings after CHECK and read-only background evaluation; the existing panel displays details, severity, and resolution status.
- OK acknowledges an alert without resolving it. Confirmed resolution and changed findings update the existing notification; incomplete analysis does not erase prior problems.
- Background evaluation skips running/busy games and pending Safe Scan recovery, verifies the database snapshot and writes only the notification registry. Unreal declarations and stale identity remain Unknown.

## 11.6 — Dependency Protection (complete)
- Evaluates current identity, dependency CHECK and verified deployment state before activation; only confirmed unsatisfied required dependencies and supported version mismatches block file changes. Optional, Unknown and Ambiguous requirements remain warnings.
- Checks active direct and transitive dependents before disable/delete, excludes optional declarations, prompts with the affected mods, and disables dependents before their provider without removing dependent mods.
- Stages the selected archive during deletion and restores previously active deployments in reverse order when a multi-mod operation fails; refreshes graph-backed CHECK and existing notifications after completion.
- Keeps UE, GE and UN recognition independent; does not download/resolve dependencies, change load order or add compatibility UI.

## 11.7 — Load Order (complete)
- Persists a separate predicted order for each game and refreshes it during CHECK and supported mod operations; game/mod changes invalidate stale results.
- Uses topological sorting for supported GE and UN declarations, including required and available optional dependencies, load-before constraints and MelonLoader priorities; reports cycles, conflicts, invalid constraints and analysis uncertainty.
- Adds a SORT check in the mod library and a central Liquid Glass dialog for ordering issues while keeping deduplicated notifications synchronized.
- Predicted order is not actual loader order and is never applied to loader configuration or mod files. UE remains undetermined when an order is needed and the profile lacks documented mount rules. Only confirmed ordering problems generate load-order alerts.
- POSORTUJ remains disabled until a documented, supported mechanism for changing actual loader order is available.

## 11.8 — Mod Compatibility (complete)
- Activates the existing lower Relay Engine ring with per-game compatibility results, independent from Virus Scan.
- Computes the percentage of positively verified active mods using current dependency CHECK and predicted load-order evidence; optional absence is ignored, while Unknown/stale evidence is not treated as compatible.
- Adds animated semantic colors, CHECK progress, three-pulse glow for new confirmed incompatibilities, and result restoration/validation on game selection.
- Background Verification may refresh the in-session display from read-only evaluation but does not persist CHECK or compatibility results.

## 11.9 — System Integration (complete)
- Adds a per-game operation gate across import, activation, loader install, disable/delete, restore, recovery, CHECK, SCAN and SORT.
- Synchronizes identity, graph, dependency CHECK, notifications, load order and compatibility after supported mod operations and Safe Scan.
- Adds planned-state dependency validation to configuration restore and preserves existing reverse-order rollback on failure.
- Keeps background verification asynchronous and read-only, skipping running games, pending recovery and active operations.
- Deduplicates operation notifications and retains separate Virus Scan and compatibility ring behavior.

## 11.10 — Dependency Analysis States (complete)
- Distinguishes unanalyzed/in-progress work, confirmed empty declarations, successful results, incomplete/failed analysis and unsupported metadata without changing persisted enum values.
- Refreshes legacy `NotAnalyzed` and interrupted `Analyzing` identity snapshots through existing CHECK flows; Unreal plugin identity remains separate from unsupported Unreal dependency analysis.
- Prevents false missing-dependency findings and notification resolutions from incomplete evidence. Analysis diagnostics remain actionable, while prior alerts resolve only after conclusive verification.
- Verifies empty manifests, malformed inputs, unknown/partial declarations, persisted notification behavior and Unreal `.uplugin` metadata with isolated regression tests.
- Includes notification bell/badge in Navi/modal blur and uses readable semantic Liquid Glass/Dynamic Push actions: blue normal, green repair/confirmation, red dangerous threat restoration.
- Adds neon-framed notification cards with separate inspect/read-only ignore actions, structured explanations and source diagnostics for every notification type; notification buttons no longer show the center glass capsule.

## 11.10 — Full Check, Round II
- Rejects stale or incomplete order evidence and incomplete compatibility scores rounded to 100%. CHECK surfaces early failures and checks SHIELD before redeployment.
- Hardens managed loader deployment and file operations with retained Windows handles, SHA-256 verification and transaction-scoped rollback copies. Updates reconcile retired registry entries without touching manual files and require prior withdrawal for live retired files owned by Relay.
- Automated regressions use isolated fixtures. Full desktop acceptance, real game/loader acceptance and endurance testing are not yet certified.

## 7.0 — Magazyn Mods (complete)
- Added the permanent per-user Mods warehouse with stable game and mod folders identified by IDs.
- Existing library records migrate to the warehouse without overwriting or deleting original archives; renames do not duplicate or move stored mod roots.

## 7.1 — Hardlink Deployment (complete)
- Deploys warehouse files through Windows hardlinks when possible and copy fallback across volumes or for mutable files.
- Records deployment paths and methods, creates backups and rolls back failed file operations without changing the status until success.
- Added a mod-library re-deployment check for active mods, with missing/invalid deployment repair and Relay Engine feedback.

## 8.0 — Relay Shield (complete)
- Integrates Microsoft Defender discovery and status reporting with the existing MpCmdRun.exe and Get-MpComputerStatus flow.
- Records real Defender scan outputs, exit codes, hashes, dates and antivirus signature versions in SQLite.

## 8.1 — Shield Mod Import (complete)
- Gates new mod imports on confirmed-clean Defender scans of both the original archive and an isolated extracted folder.
- Uses bounded, Zip Slip-safe extraction with temporary-folder cleanup and blocks threat, unavailable, interrupted and inconclusive outcomes.
- Stores Shield history and security reports in `%APPDATA%\Relay\Shield\shield.db`, migrates existing relay database records without retaining infected files.

## Safe Scan (complete)
- Withdraws active deployments before scanning the selected game's permanent archives and nonempty working folders, and restores only previously active mods with clean, unchanged results.
- Refuses operation while the selected game is running and persists recovery state in `shield.db` to restore or keep deployments withdrawn after interruption or crash.
- Failed or unconfirmed withdrawals remain pending and are reported; neither a new scan nor CHECK clears the state automatically.
- Persists per-game, per-mod results and verifies content hashes on selection and file changes; the ring shows clean mods divided by all mods or `BRAK DANYCH` when none have current results.

## 9.0 — Durable game backups (complete)
- Creates `%APPDATA%\Relay\Backups` and a stable per-game folder when Relay starts or a game is added.
- Copies only existing game files immediately before a mod overwrites them; backup paths mirror the game's relative file paths.
- Verifies backup content with SHA-256, preserves the first backup, and aborts deployment if backup creation or verification fails.
- Uses real file copies rather than hardlinks and keeps per-mod rollback backup paths stable across mod restarts.

## 9.1 — Background Verification (complete)
- Runs read-only checks after startup recovery and every 15 minutes for required backups, active deployment files, disabled-mod leftovers, hardlinks, and copies.
- Skips running games and games with active install, CHECK, or Safe Scan operations; discards findings if an operation overlaps a verification.
- Recomputes SHA-256 for file integrity instead of trusting unchanged size and timestamps. Reports problems once per issue without progress UI, repairs, or mod-status changes.
- Allows user-confirmed recovery of orphaned deployment records; restores only verified backups when the deployed SHA-256 still matches and blocks unsafe or ambiguous changes.

## 9.2 — Transactional installation recovery (complete)
- Persists install transactions and per-file intent in `relay.db` before modifying game files; stages deployments and atomically moves them into place.
- Rolls back failed installs in reverse order, restoring verified pre-install bytes, removing only transaction-owned deployments, and restoring the prior deployment registry. The permanent original backup remains separate.
- Recovers incomplete transactions at startup before Background Verification. If a target no longer matches the deployed file or original backup, preserves it and blocks rollback rather than overwriting unknown content.
- Reports install failures and blocked recovery through a detailed notification and persistent red Relay Engine error state until the notification is opened.

## 0.4 — Mod catalog
- Persist mod metadata and user-selected archive sources without extracting or executing content.
- Add safe archive inspection, input validation, and honest scan/status presentation.
- Specify original-file backups and reversible change records before enabling deployment.

## 0.5 — Reversible deployment (implemented in 9.2)
- Transactional deployment, persistent recovery, and conflict-safe rollback are implemented and covered by infrastructure tests.

## 12.0 — WALKI Conflict Core (complete)
- Central per-game file index and conflict graph persist in the existing SQLite database.
- Uses deployment registry and disabled mod storage archives; normalizes target paths and verifies ordinary file SHA-256 values.
- Detects shared, conflicting, potential and declared conflicts without analyzing PCK/PAK/UTOC/UCAS/DLL internals or changing mod files.
- Reuses dependency declarations and graph identity resolution, retains evidence/provenance and isolates data per game.

## 12.1 — WALKI Conflict GE (complete)
- Adds read-only PCK 3.x/4.x metadata and resource-path indexing, with bounded archive and `mods-unpacked` resource analysis.
- Adds static Godot script, manifest, hook, extension and incompatibility conflict evidence to the existing graph.
- Keeps encrypted, corrupt, unsupported and target-ambiguous findings Unknown without modifying packages or game files.

## 12.2 — WALKI Conflict UE (complete)
- Adds bounded PAK footer/index and Mount Point analysis, plus UTOC/UCAS completeness grouping.
- Indexes supported Unreal archive assets, INI configuration values and `.uplugin` metadata statically.
- Routes conservative asset, configuration and plugin findings through the existing conflict graph; incomplete/unsupported containers remain Unknown.

## 12.3 — WALKI Conflict UN (complete)
- Adds static PE/.NET assembly, plugin, loader/runtime, Harmony/HarmonyX and Unity asset/config indexing.
- Uses the existing graph and archive mechanisms; repeated Assembly identities and differing runtime evidence remain conservative.
- Broken DLL metadata and dynamic Harmony targets remain Unknown; no mod methods, patches or package files execute or change.

## 12.4 — WALKI Conflict Resolution Preparation (complete)
- Persists conflict CHECK results per game and publishes deduplicated active conflict notifications.
- Builds evidence-based multi-mod resolution plans and SMART RECOMMENDATION candidates.
- Applies confirmed user decisions through existing disable, dependency and rollback mechanisms.
- Adds ZASTOSUJ and NIC NIE RÓB actions to existing notification details; no full 12.5 visual screen or new top-level CHECK button.

## 12.5 — WALKI System Integration (complete)
- Adds the central notification-backed conflict resolution modal with mod selection, known/unknown versions, green/red states and evidence-backed PROPONOWANE.
- Integrates confirmed and potential WALKI findings into the existing Mod Compatibility ring without changing Virus Scan.
- Preserves existing rollback, dependency, notification and operation-gate behavior; NIC NIE RÓB changes no mod state.

## Later
- Add opt-in VirusTotal API v3 integration using user-provided secret storage and explicit scan states.
- Build future game profiles on the profile-ready configuration snapshot contract; define cross-game mod identity mapping and compatibility checks before adding profile UI.
- Keep future compatibility results scoped to the selected game's mod library.
- Add game/mod discovery only with explicit user consent and transparent results.
