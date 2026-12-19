# RELAY 16.4.0 — FINAL FULL CHECK (local test package; not an official release)

RELAY is a modular Windows desktop application for managing game mods. Version 16.4.0 is a local final-check test build; it is not an official RELAY 17.0 release and is not certified or approved for public distribution.

The application uses C#, .NET 10, Avalonia UI and MVVM separation while retaining its orange-and-black design system. The 16.4 packaging process is defined in `eng\Build-Distribution.ps1`; review `distribution\KNOWN-LIMITATIONS.txt` for release gates and unverified scenarios.

For a separate local candidate without replacing the existing package, pass a unique
`-OutputLabel` to `eng\Build-Distribution.ps1`. On a shared host, use
`-SkipEicarOnSharedHost`; the resulting package report identifies the excluded
tests and does not certify the new installer.
Packaging rebuilds without debug symbols and rejects published files containing the current repository or user-profile path; this check does not prove that every possible secret or private datum is absent.

Relay opens directly to its main window while initialization continues asynchronously. Startup errors are shown in the window and logged when possible.

## ENGINE & UI OPTIMIZATION (Relay 15.4)

Startup no longer performs full mod-Warehouse migration or creates all per-game backup folders before the library is visible. STORAGE migration runs after the game cards are loaded, and backup folders are created only through their existing game operation. The startup logo animation and artificial startup delay are absent.

Mod and BAG lists use Avalonia `VirtualizingStackPanel` panels. Mod text search updates existing items instead of clearing and rebuilding the collection. SMART REPAIR plans are cached for their diagnostic signature and bounded to 256 entries. SHIELD caches only `CLEAN` scans for 10 minutes, keyed by SHA-256, size, write timestamp and signature state; threats and inconclusive results are never cache hits.

UI frame, startup and GPU measurements require a real Avalonia window session and are not fabricated here. Focused validation covered 128 UI/engine/diagnostic tests. No visual components or notification button layout were rebuilt.

## CORE OPTIMIZATION (Relay 15.3)

Relay uses short-lived game/mod list caching with write invalidation and a 128-game cache bound. Identical mod upserts return without rewriting SQLite or re-running graph/conflict invalidation. STORAGE shares a bounded SHA-256 cache keyed by full path, file size and last-write timestamp, so unchanged archives avoid repeated full-file hashing while changed files are rehashed.

SQLite now enables WAL, a 5-second busy timeout and bounded connection waits. Existing databases gain justified indexes for Mods(GameId), DeploymentRegistry(GameId), InstallTransactions(GameId, State), relay SHIELD SHA-256 and Smart Repair history. EXPLAIN QUERY PLAN and synthetic 1,000-mod tests verify indexed game reads and cache invalidation. No cache result is used as security or compatibility evidence.

## DIAGNOSTICS FULL CHECK (Relay 15.2)

Relay 15.2 audits DIAGNOSTICS and SMART REPAIR without weakening evidence or repair safeguards. Repair plans revalidate their active diagnostic, game/mod identity and recovery copy before writing; unknown missing/corrupt file causes remain manual. Successful repair requires clean SHIELD evidence and post-deployment verification; repair events are resolved only after a verified result. Current archive backups are SHA-256-copied before replacement and verified again during rollback.

Real, read-only validation inspected Cult of the Lamb's stale `output_log.txt` and found no recent log or loader log to establish a current failure. Three real COTL archives were identified in STORAGE and hashed; Microsoft Defender completed archive scans with exit code 0. This does not establish Defender threat detection where Defender signatures are unavailable and it does not execute archive or game code.

## 14.9.2 operation and dependency hotfix

Routine background verification has cancellable per-game read leases: a user operation preempts that game's verification without allowing concurrent writers. Display-only compatibility calculated by an interrupted verification is discarded. Failed background dependency checks report per-game diagnostics and do not discard other games' results. A saved stale SORT snapshot is unavailable evidence, not an analyzer failure: synchronization logs the mismatch and preserves existing findings without rewriting SORT.

Remote dependency enrichment no longer extends the file-operation gate after activation has been blocked or CHECK has finished. Lookup generations prevent an older cancelled/completed search from clearing a newer search or overwriting its notification. Standard Thunderstore manifests with an empty project URL can be confirmed only when exact official name/version, the matching empty URL and a nonempty complete package-dependency list agree.

When fresh, complete official evidence identifies a mod as belonging to another game, Relay shows the game-mismatch warning instead of that mod's dependency and update notifications. The underlying findings are retained; uncertain, partial, stale or manually assigned evidence does not hide them. Background notification synchronization makes no network requests.

## DIAGNOSTICS (Relay 15.0)

DIAGNOSTICS stores evidence-backed Relay and game issues in `relay.db` and presents them through the existing notification panel; it adds no NAVI tab and performs no repairs. Events retain problem kind, source/time, game and matched mods, cause confidence, consequences, technical evidence, recommendations and recoverability. Errors reported through the central operation handler and Background Verification are persisted, while CONNECT, update, dependency/conflict CHECK, SHIELD, FAST INSTALL, storage/deployment, startup and background runs record elapsed-time samples. Samples include process CPU and working set where available; unavailable lock, API or disk measurements remain unknown rather than being reported as zero.

Game log analysis is read-only and incremental. It examines only changed bytes in existing, recent (up to 30 days) candidate logs, with a 512 KiB per-file read cap, 12 files and 50 findings per game scan. Candidates include Unity `Player.log`/`Player-prev.log`, legacy game-root `output_log.txt`, BepInEx/MelonLoader logs, Godot app-user-data and Godot Mod Loader logs, Unreal `Saved/Logs`, and bounded recent crash reports. Missing files are ignored; stale logs are skipped. Mod correlation uses exact names and existing CHECK/WALKI/SORT evidence, never install recency. A log message alone does not establish a mod as the cause.

Log and diagnostic text is sanitized before persistence; API credentials and tokens are never copied from CONNECT configuration. Relay does not launch games or mods, inspect by executing code, or change game/mod files during diagnosis. The 15.0 model and recommendations are preparation for 15.1 only: no automatic SMART REPAIR is implemented.

## SMART REPAIR (Relay 15.1)

SMART REPAIR creates an evidence-bounded repair plan only after DIAGNOSTICS has identified a mod or file problem. It can restore a missing/corrupt mod archive from a verified STORAGE recovery copy, re-deploy an active mod through existing deployment and rollback mechanisms, and re-run SHIELD plus deployment verification. Loader repair, conflicts and disabled dependencies remain manual or recommendation-only until a supported verified action exists.

Every apply action is blocked while the game runs or another game operation modifies files. Repair saves configuration snapshots where the existing configuration service is available, uses a temporary verified copy of the current archive, and records completed/failed actions in `SmartRepairHistory`. An unknown cause or missing recovery copy produces no destructive action. No missing mod is downloaded or installed automatically.

### 14.9.1 foundation

Blocked activation now publishes the existing dependency notification before CONNECT searches and enriches that same notification afterward. Standard Thunderstore manifests with unqualified package names retain their typed package requirements alongside DLL plugin IDs; Relay never guesses a package from a plugin name. Verified community-specific pages replace obsolete generic Thunderstore API links. Exact official game evidence can block wrong-game deployment; missing, stale or ambiguous evidence cannot establish incompatibility. Background Verification does not run remote dependency searches, and no dependency is downloaded or installed automatically.

An original archive filename is only a Thunderstore lookup candidate: the exact manifest name/version, project URL (including matching empty values under the 14.9.2 conditions) and dependency declarations must agree with the official version metadata before its namespace can be verified. Confirmed version-specific package aliases are available to the dependency graph without changing `Mod.Id`, original manifest IDs or plugin GUIDs.

## Projects

- `Relay.App` — Avalonia desktop application, views, and MVVM presentation.
- `Relay.Core` — domain models and service contracts.
- `Relay.Infrastructure` — SQLite game library, AppData storage, game detection, icon handling, logging, and dependency registration.
- `Relay.GameProfiles` — foundation for future game-specific profiles.
- `Relay.Tests` — automated interface and infrastructure tests.

## Game library

Use Navi's **+** button to enter a name or search the Steam catalog, then select an existing game folder. A selected result provides the name and Steam identifier and can supply official artwork. You can also enter the name and platform manually and choose an icon.

Game entries are stored in SQLite at `%AppData%\Relay\relay.db`; imported icons are stored under `%AppData%\Relay\GameIcons`. The library rejects missing paths and duplicate install locations. Removing a game only removes its Relay entry and never deletes the installed game. If an installed game is moved, Relay keeps its entry and shows a location warning.

Game detection is user-initiated. Relay does not automatically launch selected executables. Game names can be searched in the live Steam catalog; suggestions include Steam artwork and a release year when Steam provides one. Selecting a result can locate its installation through Steam library manifests, including additional libraries. Entering a name manually remains possible when the catalog is unavailable. The executable is not required for new entries.

Engine detection calculates Unreal Engine and Godot Engine scores independently from real folders, files and executable signatures. Unreal entries use the UE tag; recognized Godot 3.x/4.x entries use GE. Ambiguous or weak results remain Unknown Engine and can request Deep Scan. Mod folders, backups and external tool folders are excluded. PCK headers and embedded PCK packages are structurally validated without loading complete executables into memory. Detection results are cached locally and invalidated when game files change.

Unity Engine is detected independently as UN from validated PE signatures, UnityPlayer imports, Unity files and folders, while reporting Mono or IL2CPP, x86/x64 architecture and a detected engine version when available. Launchers, installers, crash handlers and mod folders are excluded. 40-69 points request Deep Scan, 70-99 recognize Unity, and 100+ confirm Unity only for strong evidence.

UE detection first uses the EXE Finder and EXE Scan 1.0: it prioritizes Shipping executables in Win64, validates PE headers and scans ASCII/UTF-16 signatures in file fragments. If no reliable executable is found, Relay automatically runs the existing UE file/folder fallback. The detected executable is cached and executable changes invalidate the result.

GE entries open the mod library. Relay supports PCK files and ZIP/RAR/7Z transport archives, detects `mods-unpacked` and `manifest.json`, recognizes Godot Mod Loader structures and validates destinations inside the selected game installation. PCK packages and valid mod ZIP archives are copied without extraction and game PCK files are never overwritten; transport archives are extracted only into Relay's temporary work folder. Loader detection reports WBUDOWANY, ZEWNĘTRZNY or BRAK POTWIERDZENIA and remains game-specific. Brotato has a dedicated profile for its integrated Mod Loader.

Catalog search and automatic installation lookup by catalog ID currently use Steam only. Existing user-selected path detection continues to inspect supported local Steam, Epic Games, and GOG manifests. Artwork and release dates depend on Steam's availability and metadata; missing metadata is not fabricated. Existing imported icons are preserved; to replace one, open the game menu and select **Edytuj grę**, then **Wybierz ikonę** and save.

For Steam entries with a catalog ID, Relay requests a horizontal Steam header image and caches it under `%AppData%\Relay\GameIcons\Banners`. This sends the Steam app ID to Steam's content server; a neutral card is shown if artwork is unavailable. Downloading and caching a banner does not modify the game folder or replace a manually selected icon.

When a Steam game's mod library is opened, Relay asynchronously loads its Steam Library Hero, or an official Steam Store screenshot if the hero is unavailable. Images are cached under `%AppData%\Relay\GameArtwork` for later visits; requests send the app ID to Steam. Entries without an ID or available artwork retain Relay's normal background. Artwork is never generated by AI and does not replace game icons or modify game files. Image and metadata failures are recorded in the Relay log.

The Virus Scan ring shows the selected game's persisted Defender results: the percentage is the number of currently verified clean mods divided by all mods in that game. The status distinguishes threats, errors and unverified mods; without any current results it shows `BRAK DANYCH`. This is a count of scan outcomes, not a guarantee of safety. The independent Mod Compatibility ring reports the percentage of active mods positively verified by current dependency CHECK and predicted load-order results. Unknown or stale evidence is not counted as compatible; optional missing dependencies do not lower the score. Its results are persisted per game after CHECK and SORT, and the ring returns to `BRAK DANYCH` when evidence becomes stale. Background Verification evaluates compatibility without saving CHECK or compatibility records and may update the in-session ring only.

BepInEx 5/6 and MelonLoader support detects loader files and inspects mod archive paths, DLL metadata and static assembly references without loading or running analyzed files. Relay uses the selected game's confirmed Unity version, Mono/IL2CPP runtime and x86/x64 architecture to choose an official GitHub release; it does not guess the game path or install both loaders together. The user must confirm installation, and confirm the exact existing files before any replacement. Verified packages are cached under `%AppData%\Relay\Loaders`, scanned by SHIELD and kept in the permanent Mods warehouse for recovery. Deployments use the existing SHA-256 BACKUP, transaction journal, FILE REGISTRY, ROLLBACK and CHECK flows. Unity version-specific compatibility is only reported when supported by inspected metadata; Relay does not invent release compatibility ranges.

Mod archives are stored permanently under `%AppData%\Relay\Mods`. STORAGE keeps a SHA-256 manifest per mod and a separate, ordinary-file recovery copy for each unique archive hash under the Mods directory; identical archives share one recovery copy, which is pruned only after successful removal of its final referencing mod. Background Verification checks both copies and reports damage without repairing files. An explicit STORAGE restore verifies the recovery copy before replacing the missing or damaged archive. A damaged recovery copy is never overwritten with unverified bytes.

Deployment uses Windows hardlinks when the warehouse and game share a volume, with copy fallback across volumes or for files that may be modified. Hardlinked deployments are not treated as independent backups. When active mods own the same verified file, disabling one owner retains the deployment for the other; the file is removed or restored only after the final owner is disabled. Original game files are backed up separately under `%AppData%\Relay\Backups` before overwrite, with immutable SHA-256-verified copies. Enable, disable and remove actions preserve the warehouse archive unless the user explicitly removes the mod.

## BAGS Core (Relay 13.0)

BAG activation, switching and deactivation run directly from the card without a confirmation dialog. Existing preflight, deployment and rollback protections remain in force; blockers and warnings appear in notifications. Successful switches refresh mod cards without generating routine success notifications, while repeated identical unread BAG warnings are deduplicated.

BAGs are persistent, per-game configuration records in `relay.db`; they do not copy mod archives or create a second mod library. Each BAG stores its own ID, name, creation and modification timestamps, active BAG marker and a list of mod IDs with saved name/version, activity choice, archive SHA-256 and supported predicted load order.

The Core and Infrastructure layers provide BAG create, edit, rename, delete and game-scoped retrieval. One mod can belong to several BAGs, and deleting a BAG removes only the BAG configuration. Mod entries remain after library removal and are marked `Removed`; missing archives are `Missing`, and version or archive changes are `Updated`. Creating or editing a BAG does not activate or deactivate library mods.

The BAG creator validates the name and reports save errors in the dialog. Successful saves update the library immediately; editing preserves removed entries and saves the name and selections together. New BAGs start with the active marker off.

Relay 13.2 adds BAG activation, deactivation and switching. Activation and switching save the original per-game configuration before the first activation, apply the selected BAG through the existing Mod Configuration and deployment safeguards, and mark the BAG active only after verified success. Deactivation restores the original configuration; if the saved configuration is unavailable, the operation reports an error and retains the active marker instead of claiming success. Only one BAG per game can be active; switching another BAG keeps the original snapshot intact until the last BAG is deactivated. Manual mod activity changes are detected and shown on the active BAG card without changing the saved state. Active BAG edit/delete actions require safe deactivation, and running games or other modifying operations block the switch.

Relay 13.3 adds BAG preflight protection. Before activation or switching, Relay verifies all mods in the target state for archive presence and integrity, saved/current versions, current SHIELD evidence, planned dependency satisfaction, WALKI conflicts, predicted load-order problems and compatibility evidence. Confirmed blockers stop before deployment and appear in notifications. Potential conflicts remain warnings. SHIELD is retried when the archive lacks a clean, current result. The operation stays transactional and uses existing configuration rollback and original-configuration restore.

Relay 13.4 integrates BAG synchronization with existing operations. Mod imports/removal, activity changes, SHIELD, CHECK, conflict, restore and BAG completion refresh BAG cards and the existing Engine rings from real mod state. Background Verification adds read-only BAG availability, archive/version mismatch, active-state mismatch and SHIELD checks; it does not activate, disable or repair BAGs. Notifications identify the BAG and problem type and reuse deduplicated verification keys. BAG switching does not restart the application or add a BAG to mod counts.

## CONNECT Core (Relay 14.0)

CONNECT keeps one source record per existing Relay mod ID and game in `relay.db`, reusing the existing IDENTITY CORE snapshot instead of generating another mod identity. Records include platform, platform game/mod/package IDs, name, author, installed version, source page, download file ID, recognition method, evidence, status and last verified time. The statuses are Confirmed, Potential, Unknown and Manual. Similar display names never establish a platform or source match.

Mod saves synchronize CONNECT data in the same SQLite transaction. Existing databases safely backfill missing records without changing Relay mod IDs; later version updates refresh the installed version, while manually linked sources remain intact. Local identity and manifest information is passed through the shared SMART DETECTION input.

## CONNECT Platform Connection (Relay 14.1)

Separate Nexus Mods, Thunderstore and mod.io adapters use their documented APIs and normalize returned metadata into CONNECT records. Lookups require exact platform identifiers or, for Nexus, the MD5 of the original archive; display names are never used as match evidence. Nexus supports `fileHash` and bounded `fileHashes` lookups, then validates the returned game/mod IDs and retrieves mod-file versions and changelogs. MD5 is only a Nexus source identifier and never replaces SHA-256, SHIELD or file-integrity checks.

Thunderstore uses exact namespace/package and community identifiers, plus exact version and changelog endpoints. The community version-history endpoint is experimental/deprecated and may deny access; Relay then marks the result partial and reports only versions it could verify, rather than inventing a full history. mod.io uses the game-scoped API and requires a game/API key for read-only GET requests. Its file list is bounded to 100 entries and explicitly marked partial when more exist.

CONNECT persists descriptions, update dates, files, known versions, dependencies and changelog with the source record. Only a single unambiguous Confirmed API result is saved automatically; manual links are never overwritten. Successful responses are cached in memory for 10 minutes. When a later request is offline, rate-limited or unavailable, cached metadata may be returned only with its failure status and an explicit stale marker; stale data is never saved as newly verified. Requests time out after 20 seconds, cap JSON responses at 4 MiB and retry only transient failures a bounded number of times. HTTP 429 responses honor `Retry-After` and are not immediately retried.

API credentials are read from Windows Credential Manager and are never written to `relay.db`, logs or source files. Generic credential target names are `Relay.Connect.NexusMods`, `Relay.Connect.ModIo.ApiKey` and `Relay.Connect.ModIo.BearerToken`. Nexus public read queries can run without a key; development may use a personal key, but a public release must register Relay with Nexus and use its assigned application credentials/SSO in accordance with the Nexus API policy. mod.io lookups do not run without a key.

14.1 does not call CONNECT during Background Verification, add UI/buttons/NAVI, download files or updates, or implement UPDATE CENTER. Live read-only validation confirmed Nexus GraphQL game/file-hash fields and exact Thunderstore package/version/changelog endpoints. Thunderstore's experimental community-history endpoint returned HTTP 403, which is surfaced as partial data. No mod.io request was made because no credential and exact user-selected mod IDs were available; this is not reported as a successful connection.

## SMART DETECTION (Relay 14.2)

After a mod archive passes the existing SHIELD import flow and its Relay record is saved, CONNECT checks the existing identity snapshot, source IDs/URLs, package manifest, current archive and selected game asynchronously. The UI/import result does not wait for network lookups, and CONNECT failure never changes the already completed import result. Nexus hashes the current original archive with MD5 first and confirms only an exact file ID/version whose game also matches; mod.io compares local MD5 only when the official API provides a checksum. MD5 is identification-only; IDENTITY CORE and SHIELD continue to use SHA-256 for integrity/security.

When a user opens a game's mod library, CONNECT also queues eligible existing mods for detection once per app session. Manual and already Confirmed sources are skipped. This is not run at startup or by Background Verification.

Thunderstore uses its exact manifest package ID and community; mod.io requires exact numeric game/mod IDs. A source is saved only when one unambiguous platform result is Confirmed. Multiple candidates, conflicting platform results, stale identity, missing credentials or unavailable APIs remain Potential/Unknown and never replace Manual or a different confirmed source. Local installed version stays distinct from remote available versions. Display names and archive filenames never establish a mod match.

No background bulk lookup runs during Background Verification. The application adds no CONNECT controls, update downloads or UPDATE CENTER. The repository contains no real Nexus/Thunderstore/mod.io archive fixtures; automated archive tests use controlled fixtures. No mod archives were downloaded for validation. A live mod.io archive check requires an authorized Credential Manager key and exact game/mod IDs.

## CONNECT Update Detection (Relay 14.4)

Background Verification checks saved mods, including disabled mods, when their update result is missing/stale and no more often than once every 60 minutes. Only Confirmed or Manual CONNECT sources are queried, through the existing platform adapters; a newly confirmed source is eligible for the next background check. Checks are asynchronous and use the adapters' existing cache, rate-limit and offline behavior.

Results are isolated by game and mod in `relay.db` and retain the installed version separately from the available version, along with status, file ID, update date, changelog, source URL, compatibility evidence and last successful check. Mod/version/source changes invalidate old results. `UpToDate`, `UpdateAvailable`, `Unknown`, `Incompatible`, `Unavailable` and `CheckFailed` remain distinct: failed API/offline checks never imply that a mod is current, and incomplete evidence never becomes a recommendation.

Update notifications reuse the existing bell panel, deduplicate by available version and retain read state. The update card shows its source, installed and available versions, and platform-provided changelog. Its Dynamic Push `AKTUALIZUJ` action is disabled until update installation is implemented; `NIC NIE RÓB` closes the details and retains the notification. Nexus recommendations require the installed file's exact variant; mod.io files require supported Windows approval evidence; loader compatibility is evaluated only from explicit declarations. Experimental versions are not recommended. Relay does not download or install updates, change mod activity, add a separate update panel or implement UPDATE CENTER.

Validation uses automated adapter/service tests and controlled SQLite fixtures; no live update check was made against real credentials or installed user archives, so live platform update availability remains unverified.

## SMART UPDATE (Relay 14.5)

Known limitation: planned dependency CHECK currently accepts status-only changes, while an update also changes version and identity. Consequently the update preflight rejects the proposed new version before replacement. Supporting updates requires a safely evaluated graph for the proposed identity; the existing guard must not be bypassed.

The existing update notification can apply an update only after the user selects `AKTUALIZUJ`. Relay rechecks that the notification, source, game, remote file ID and version are still current, blocks updates while the game is running or Safe Scan recovery is pending, and stops if the current deployment cannot be verified. Nexus, Thunderstore and mod.io downloads use their official adapters and their current authorization/access rules. If direct download is unavailable, Relay opens the validated platform page and accepts a single archive chosen by the user; SHIELD and exact source/file/version evidence must pass before replacement.

During update preparation Relay holds the selected archive open with read-only sharing on Windows and verifies the stored copy against the SHIELD scan's SHA-256. These checks do not establish that the remaining update transaction has passed end-to-end testing.

The existing Relay mod ID, source link, BAG membership and active/disabled state remain in place. New archive and extracted files receive their own Microsoft Defender scan; previous-version results are not reused. Active replacement uses Relay's existing verified backup, file registry, transactional deployment, CHECK/WALKI verification and rollback. User-edited or otherwise unverified deployments are blocked rather than overwritten without consent. Disabled mods stay disabled and are not deployed during update.

The notification displays the platform, installed and available versions, actual proposed-release date or `Data wydania nieznana`, the original plain-text platform changelog, R SHIELD status and actual download progress. `NIC NIE RÓB` changes no mod state. Relay does not automatically install updates or fetch updates in the background. Automated tests cover platform download guards and stale/busy preflight; live update/download checks were not run because no authorized credentials and suitable test archives were available.

## SMART DEPENDENCY FINDER (Relay 14.8)

Missing direct and transitive dependency targets use the existing CONNECT platform adapters asynchronously. Exact Thunderstore package IDs, Nexus/mod.io platform URLs and available platform metadata are the evidence boundary; archive or display-name similarity does not confirm a source. Confirmed matches expose a validated HTTPS official page, author, proposed compatible version and release date. Potential, unknown and unavailable matches never create a false official link.

The existing dependency notification groups findings for the active source mod and shows each recognized target in the existing Liquid Glass notification surface. `OTWÓRZ STRONĘ` opens only a confirmed official platform URL, while `NIC NIE RÓB` closes details without downloading, installing or changing mod state.

Dependency source URLs, dependency page links and manual-update page links are validated against the platform and recorded game/mod or package identifiers. Stale lookups do not expose confirmed links, and a manually selected update archive requires a fresh confirmed match with exact source identifiers. A mod.io slug is not assumed to represent a numeric ID, so a link is withheld when that association cannot be proven from the stored identifiers. Version matching covers the declared dependency version constraint, not independent game/loader compatibility; inactive or deprecated versions are excluded and release dates are not borrowed from unrelated files.

## FULL CHECK (Relay 14.9)

The 14.x audit is incomplete and does not establish that the complete CONNECT/update transaction boundary works. Integration findings, including insufficient page-identifier validation, have been fixed and covered by automated tests. A further planned-CHECK limitation currently blocks update preflight as described above. The full automated suite passes 403/403 tests; Debug and Release builds have zero warnings and errors.

Public Thunderstore package and exact-version endpoints were read successfully. A public official BepInEx archive downloaded successfully and Microsoft Defender returned `no threats` with SHA-256 `f99b6302b6bdca5bab26f275c261cca448b29bbac34eaa5cbebb42c4246fb244`. Synthetic 0/10/100/1000/10000-mod scalability tests pass. The isolated EICAR archive test passed with Defender enabled and its scanner available; Relay also recognizes the test signature locally, so this does not prove that Defender itself identified it. Relay desktop startup was smoke-tested, and the process was stopped cleanly after verification.

In a separate direct Defender test, `MpCmdRun` reported no threats for both an EICAR ZIP and the 68-byte EICAR file whose MD5 matched the official test signature. This environment's Defender detection therefore remains unverified despite Relay's local EICAR recognition; no Defender settings were changed.

Nexus Mods live API checks and mod.io live checks require credentials, exact target IDs and authorized fixtures. No Relay Nexus/mod.io Credential Manager targets are present. Real platform update installation, browser UI interaction, process-crash recovery and PC-restart recovery scenarios were not executed in this environment.

## System Integration (Relay 14.7)

Relay synchronizes CONNECT and update state after mod import/removal, source or version changes, successful updates or restores, BAG switches and external file changes. Update notifications are deduplicated and stale findings are removed only after a real successful resolution or installed version change. Existing game-operation gates prevent overlapping update, restore and verification work.

Manual previous-version restore uses the existing mod-card menu, never a separate update panel or button. The action is displayed only when the latest completed update transaction contains a SHA-256-verifiable previous archive/work backup. Restore resumes the existing transaction recovery path, rechecks R SHIELD where the previous files are backed up, preserves the current activity snapshot and refreshes CHECK, WALKI, SORT, BAG, Virus Scan and Mod Compatibility evidence after completion.

Background update verification remains asynchronous and read-only. It keeps the 60-minute update cadence, uses the existing API cache/limits and offline retry cooldown, skips running/busy games and pending Safe Scan recovery, and never downloads or installs updates.

Automated validation includes Debug/Release builds and tests, excluding three EICAR-sample cases on the shared host. Live Defender/EICAR, authorized platform update downloads and process-crash deployment recovery require isolated credentials, archives and fixtures that are not present in the repository environment.

## UPDATE PROTECTION (Relay 14.6)

Before replacing a mod, Relay records an atomic SQLite update journal, saves the current mod-configuration snapshot, retains the previous archive in permanent STORAGE, and creates a separate SHA-256-verified copy of the previous archive and extracted work files under `%APPDATA%\Relay\Backups\Updates`. It blocks the update if the prior archive or required recovery data cannot be verified. The journal captures the prior mod/source records and BAG snapshots without changing saved BAG contents. Recovery refuses to remove a work directory that differs from the verified old snapshot; until new-version work files can be verified separately, some restores remain blocked to preserve user data.

The proposed version is evaluated against dependency CHECK, WALKI conflict analysis and SORT load-order prediction for the game and affected BAG configurations. Supported Unity loader file mappings are also compared with verified staged content, but staged resources, other engines and ambiguous layouts are not completely analyzed; the update conflict preflight remains a release blocker. Newly confirmed required dependency, conflict or load-order failures block installation; uncertain evidence and potential conflicts are surfaced as warnings. Existing per-file deployment journals and rollback remain responsible for game-file restoration. Interrupted update transactions are recovered after Safe Scan and installation recovery and before Background Verification.

WALKI previews read their refreshed index and recorded activity in one rolled-back SQLite transaction, without persisting the preview index or edges. Findings involving activity changes in a hypothetical configuration remain Unknown instead of being presented as confirmed results from the current deployment; this is not a full staged-content analysis.

For updates, a separate rolled-back preview indexes supported resources in the staged archive for Godot, Unreal and Unity, including PCK entries up to 16 MiB and PAK entries up to 32 MiB inside supported archives. Conflicting duplicate paths within one mod remain Unknown. Possible matches for the current configuration and BAGs are reported only as uncertain warnings; package layouts, deployment mappings and unsupported resources are not fully verified.

For uniquely named nested IoStore UTOC/UCAS pairs within the 32 MiB per-entry limit, the preview also searches a bounded UTOC header for possible resource paths. This heuristic does not verify the container format or payload; incomplete, duplicate, oversized and unlisted pairs remain Unknown.

WALKI bounds actual bytes read for indexed Godot, Unreal and Unity archive entries and standalone Unity assets/assemblies. Oversized or unreadable indexed resources remain Unknown rather than being treated as analyzed.

For supported staged Unity file comparisons, currently active mods use their actual registered deployment paths only when their source and destination bytes match the recorded SHA-256 and size. The deployment evidence is revalidated before blocking or changing files; unavailable evidence remains a warning.

No update runs without the existing user action, and no new update panel or button is added. Automated validation covers SQLite journal persistence and existing update/BAG preflight tests. Live Defender/EICAR, real platform downloads, game-file interruption and manual previous-version restoration were not exercised in this environment.

## Mod identity (Relay 11.0)

Each library record keeps its existing Relay ID and persists a separate identity snapshot in `relay.db`. The snapshot records the assigned game, original package ID when present, metadata name/author/version, engine, required loader/runtime, source, confidence, archive SHA-256, and a SHA-256 fingerprint of analyzed working content. Plugin identities are stored separately from package identity, so one archive can contain multiple plugins and identical display names do not collapse different IDs or versions.

Identity analysis reads Godot and Thunderstore `manifest.json` files, Unreal `.uplugin` descriptors, and Unity BepInEx/MelonLoader metadata. DLL inspection uses `PEReader` and `System.Reflection.Metadata`; mod code is never loaded or executed. Missing or conflicting metadata remains Unknown or is reported as a warning rather than fabricated. Archive and working-content changes trigger refresh during library scanning or CHECK; Background Verification only reports stale/legacy identity data and does not analyze or alter mods.

## Godot dependency declarations (Relay 11.1)

Godot identity analysis also records declarations from `manifest.json` files in the working mod folder and supported archives, including `mods-unpacked/{Namespace}-{ModName}` layouts. It preserves required and optional dependencies, `load_before`, incompatibilities, and compatible game/loader version requirements. Thunderstore package dependencies keep their package ID and package version separate from Godot mod IDs.

Declarations and their source paths are stored in the existing identity snapshot in `relay.db`. Analysis distinguishes a valid manifest with no declarations from a missing or malformed manifest, flags duplicate, conflicting and self-referential declarations, and refreshes with changed archive or working content through existing analysis flows. Background Verification only reports stale identity data. Relay 11.1 recorded declarations only; graph queries were added in Relay 11.4.

## Unity dependency declarations (Relay 11.3)

Unity dependency analysis statically reads BepInEx 5/6 plugin attributes and MelonLoader assembly attributes using `PEReader` and `System.Reflection.Metadata`. It records hard/soft plugin dependencies, incompatibilities, process/game/runtime/platform requirements, loader version/build constraints, and Melon priority without applying any load-order changes. BepInEx 5 version strings are retained as minimum-version requirements; BepInEx 6 strings are retained as exact versions or ranges, and unknown loader-version context is not guessed.

Thunderstore `manifest.json` dependencies use the existing package-ID parser and remain distinct from mod IDs. Explicit assembly declarations are retained as assembly targets. Assembly references are only inferred library/loader/runtime declarations when they are not framework, Unity/game, or package-local assemblies; they are not treated as mod IDs. The analysis refreshes through the existing import, content-change and CHECK flows. Relay 11.3 records declarations only; graph queries were added in Relay 11.4.

## Dependency graph (Relay 11.4)

`IModDependencyGraphService` exposes an independent directed graph per game, plus direct/transitive dependency and dependent queries. A per-source registry in `relay.db` materializes declarations from the existing identity snapshots. Mod identity and registry rows are synchronized in the same SQLite transaction; only a source whose declarations changed has its edge rows replaced. Startup migration backfills registry rows from existing snapshots without changing Relay mod IDs or deleting identity data. Older snapshots without an analysis timestamp remain readable and report an unknown date.

Targets are linked only by typed identifiers that resolve uniquely within that game's library. Shared targets use one graph node, while missing, unknown-confidence and ambiguous targets remain unresolved instead of being joined by display name. Package, contained-plugin, assembly/library and explicitly managed loader identities remain distinct. A target can be present in the library but inactive; the graph reports library presence and active installation separately.

The graph reports dependency cycles using iterative strongly connected components, so cycles and self-references cannot cause unbounded traversal. Removing a dependency provider leaves other mods' declarations intact and the target becomes unresolved; removing a declaring mod removes only its outgoing declarations. Import, content refresh and CHECK update that mod's registry rows; there is no full-graph rewrite. This stage adds no dependency blocking, downloading, version resolution, load-order changes or UI.

## Dependency CHECK (Relay 11.5)

The existing CHECK first refreshes stale identities and preserves its active-mod deployment verification/repair behavior, then checks every mod in the selected game's graph. It evaluates direct and reachable required/optional declarations, installed and active state, deployment verification, typed target ambiguity, and supported version requirements. Version comparisons support numeric minimums, exact versions, comparison operators, and bracket intervals; unsupported or unavailable version semantics remain `Unknown`.

Results are stored transactionally in `relay.db` per game and source mod, including status, target identity, required/actual version, declaration provenance, content hash, analysis time and cycle membership. Mod or game updates invalidate the affected game's saved results. Cycles are recorded as graph information and do not by themselves fail CHECK. Missing required dependencies, disabled dependencies, version mismatches, ambiguous identities and declared incompatibilities are reported; `OptionalMissing` does not count as a problem. Incompatibilities use the additional `Conflict` status.

Notifications are deduplicated and limited to active source mods. CHECK does not change activation, download dependencies, change load order or add UI. Background Verification remains read-only. The current Unreal parser provides plugin identity but does not yet emit Unreal dependency declarations; those mods therefore remain `Unknown` rather than being reported as dependency-free.

CHECK distinguishes `NotAnalyzed`, `Analyzing`, `NoDependencies`, `Succeeded`, `Partial`, `AnalysisFailed`, `Unknown`, and legacy `Failed` states. Only a successfully read supported manifest or dependency source with no declarations is `NoDependencies`; absent unsupported metadata, including current Unreal dependency metadata, remains `Unknown`. Legacy `NotAnalyzed` and interrupted `Analyzing` identity snapshots are considered stale and retried through existing CHECK identity refresh. CHECK does not infer a missing dependency from declarations in an Unknown or partial analysis. Failed/partial analysis, ambiguous declarations and a missing Godot manifest remain actionable diagnostics, not confirmed dependency failures. Incomplete evidence preserves prior confirmed alerts; only a conclusive recheck can resolve them. It does not traverse dependencies of an absent or disabled optional target. For BepInEx and MelonLoader it also inspects the selected game's existing loader files without running them; incomplete or unsupported evidence remains Unknown. The database snapshot is checked before results are saved, and saved results are not returned when mod identity is stale. Freshness uses archive size/write time and working-folder metadata, not continuous content hashing.

## Dependency notifications (Relay 11.5.1)

The existing notification panel stores dependency findings in `relay.db` after CHECK and background verification. Active source mods receive individual, deduplicated alerts, including optional absence and uncertain results. Details show the target, version requirements, status and declaration provenance. **OK** marks an alert as read, not resolved; a later confirmed resolution or changed finding updates the saved alert and makes it unread again. Incomplete analysis and inactive source mods do not falsely resolve previous findings.

Notification actions use Liquid Glass and Dynamic Push: normal actions such as OK/details are blue, verified deployment repair and its confirmation are green, and dangerous threat-restoration actions are red. The bell and unread badge follow Navi/modal backdrop blur; the notification popup remains sharp.

The notification panel and Relay dialogs share a rounded black surface with the same all-around neon-orange halo as the game-card three-dot menu and a neon vector grid that fades from the upper-left corner. The grid moves only while visible and respects the animation setting. The area beneath standalone dialog text is darkened by up to 45% with softly fading edges, without blurring the text or grid; controls with their own surface (buttons, drop-downs, fields) are not shaded. Use `ContentControl` with `Classes="modal-surface"` for new Relay dialogs; the theme supplies `AnimatedGridBackground` and the local shading without changing the backdrop or button styles.

Game add/edit uses compact platform and version fields. The platform menu opens directly beneath its field without resizing the dialog, supports scrolling and closes when an option is chosen or the user clicks outside.

Each card offers blue **SPRAWDŹ** (inspect) and red **IGNORUJ** (ignore): ignoring only marks the entry read and retains it, without resolving the problem or changing files. Dependency acknowledgement uses the existing persistent registry; other notifications retain their session-only read state. Reports separate what happened, recommended actions and useful facts; expandable **SZCZEGÓŁY** shows available source diagnostics for every notification type. Notification buttons retain Dynamic Push without the center glass capsule.

Direct missing, disabled and version-conflicting requirements are high severity; a missing optional dependency is low, an optional mismatch is medium, and uncertain or transitive impact is unknown. Background evaluation does not refresh identity, save CHECK results, change mod status or alter game files; it may write only the notification registry. It skips running or busy games and pending Safe Scan recovery. Stale identity and unsupported Unreal dependency analysis remain unknown, not proof that dependencies are satisfied.

A source with `NotAnalyzed`, `Analyzing`, or `Unknown` and no confirmed declarations remains informational and does not create a missing-dependency notification. On startup, Relay removes old notifications created solely from those analysis states, even if they were marked resolved. Genuine findings and actionable diagnostics such as failed/partial analysis, ambiguous declarations, and missing Godot manifests remain in the notification registry.

## Dependency protection (Relay 11.6)

Before activation, Relay refreshes stale identity data and evaluates the selected mod's current dependency CHECK against verified deployment state. Confirmed missing/disabled required mods, libraries or loaders and confirmed version mismatches block file changes with the reasons shown; optional, unknown and ambiguous requirements do not block and are reported as warnings.

Before disabling or deleting a mod, Relay traverses its required dependents, including transitive dependents, and lists only active mods for confirmation. Optional dependencies are excluded, cycles do not cause repeated operations, and mods are disabled from deepest dependent to provider. Deletion removes only the selected mod; dependent mods are only disabled. Archive removal is staged, and a failed multi-mod operation restores prior deployments in reverse order and reports incomplete rollback explicitly.

After an operation, Relay refreshes graph-backed CHECK results and synchronizes the existing dependency notifications. Operation messages use that same notification panel without duplicating the persistent dependency findings from Relay 11.5.1. No dependencies are downloaded or resolved, and this stage does not change load order or add compatibility UI.

## Load order (Relay 11.7)

Relay calculates a stable, per-game predicted order for active Godot (GE) and Unity (UN) mods from supported dependency-graph declarations. Required dependencies and available optional dependencies are ordered before their dependents; documented load-before constraints and MelonLoader `MelonPriority` are included. The evaluator also accepts graph-level `LoadAfter` relations, although current analyzers do not emit them. Lower MelonLoader priority values sort earlier. The topological evaluator reports cycles, conflicting constraints, unavailable required targets and insufficient analysis rather than claiming an invalid complete order.

The mod-library SORT control refreshes and presents the selected game's result. No active mods, or one mod without external ordering requirements, need no sorting. When ordering is needed, missing rules or metadata make a result undetermined, while an explicitly unsupported Unity loader is reported separately. Incomplete or stale analysis cannot confirm a new ordering problem. The result is persisted in `relay.db`, refreshed by CHECK and supported mod operations, and invalidated when game or mod data changes. The order is Relay's prediction only: it is not observed from or applied to a loader. POSORTUJ remains disabled; Relay does not change loader configuration or mod files.

## Mod Compatibility (Relay 11.8)

The existing lower Relay Engine ring is independent from Virus Scan. It counts positively verified active mods once each, based on current dependency CHECK results and the predicted load order; required dependency, supported version, loader/library, incompatibility and ordering evidence comes from the existing dependency systems. Missing optional dependencies do not lower the score. Missing or Unknown evidence is not treated as compatible. An incomplete result cannot round up to 100%. Blue means all active mods passed the available checks, yellow means a warning or incomplete verification, red means a confirmed incompatibility, and gray means no active mods or no current data.

CHECK shows actual verification progress separately from the final score. Results are saved per game and revalidated against current snapshots on game selection; stale results are not presented as current. A newly detected confirmed incompatibility flashes the existing ring glow three times. Background Verification recalculates a display-only result in memory; in keeping with its read-only contract, it does not persist compatibility or CHECK results. This score reflects only checks Relay can perform and is not a guarantee that mods will work.

## System Integration (Relay 11.9)

Relay 11.9 uses one per-game operation gate across import, installation, loader operations, Safe Scan, CHECK, SORT, restoration and deployment recovery. A game operation blocks automatic background verification and prevents competing CHECK, SCAN or SORT runs for that game. Add/import and activation still use SHIELD, identity, graph, dependency CHECK, load-order and compatibility synchronization after the file operation; Safe Scan and restore paths refresh the same existing results after completion or rollback.

Configuration restore blocks while the game is running or a pending Safe Scan recovery exists, verifies SHIELD and archive integrity, and evaluates the planned active states before changing files. A confirmed required dependency problem blocks restore without activation; post-restore CHECK and compatibility synchronization use the existing dependency and load-order services, while failures report and use reverse-order rollback. Background Verification remains read-only and skips running games, pending recovery and active operations. Operation and dependency notifications are deduplicated instead of creating repeated alerts for unchanged state.

## Conflict Core (Relay 12.0)

Relay 12.0 adds a per-game mod file index and central conflict graph in `relay.db`. The index combines existing `DeploymentRegistry` records with indexed entries from disabled mod archives, normalizes destination paths and retains source, size, SHA-256, engine, loader and activity data. The first conflict pass compares only ordinary deployed or archived files and deliberately excludes PCK/PAK/UTOC/UCAS and DLL internals.

Identical files at the same normalized destination are classified as `SharedFile`; different verified contents are `FileConflict` for active mods or `PotentialConflict` when disabled mods are involved. Ambiguous or missing hashes remain `Unknown`, and declared incompatibilities use the existing identity/dependency graph metadata. Graph edges are deduplicated, retain all mod members and separate `Current`, `Potential` and `Mixed` scope. No conflict result is presented as a compatibility guarantee, and no files or load-order settings are changed.

For active deployments, WALKI must also verify the current destination's SHA-256 and size against each owner's registry entry. A missing, locked or mismatched deployment makes its shared-path finding `Unknown`, rather than treating the same on-disk bytes as proof that all owners contain identical files.

## Godot conflict analysis (Relay 12.1)

Relay 12.1 adds bounded Godot conflict indexing for PCK headers and Godot ZIP/7Z/RAR archives. It records ordinary scene, resource, texture, model, audio, shader, script and configuration resources, plus static `extends`, function, hook and extension declarations from scripts and Godot Mod Loader manifests. PCK entries are read without extracting into the game folder. Unsupported, corrupt or incomplete PCK data remains `Unknown`; no resource, script or package file is modified.

## Unreal conflict analysis (Relay 12.2)

Relay 12.2 adds conservative read-only Unreal PAK/IoStore conflict indexing. PAK footers, mount points and reliably recoverable resource paths are indexed without extraction. UTOC/UCAS pairs are retained as one logical container set and incomplete, encrypted or unsupported data remains `Unknown`. Unreal ZIP/7Z/RAR archives are inspected statically for `.uasset`, `.uexp`, `.ubulk`, `.umap`, INI and `.uplugin` metadata. Configuration keys use section/key/value evidence, while plugin IDs preserve engine-version metadata as potential conflicts; no automatic resolution or load-order change occurs.

## Unity conflict analysis (Relay 12.3)

Relay 12.3 adds read-only Unity Assembly/Harmony/asset indexing to the existing WALKI graph. DLL files are inspected through the existing PE/.NET metadata mechanism for assembly identity, version, references, loader/runtime and architecture. HarmonyX/Harmony patch types are indexed conservatively when detectable, while dynamic targets remain `Unknown`. AssetBundles, `.assets`, `.bundle`, textures, models and Unity configuration keys are indexed statically. Identical assemblies/assets do not become conflicts; differing versions, runtime/loaders and same-key configuration values receive only evidence-backed outcomes. No DLL methods or mod code are executed.

## Conflict Check and resolution preparation (Relay 12.4)

Relay 12.4 persists per-game conflict CHECK results and prepares multi-mod resolution plans using existing graph, dependency and deployment services. SMART RECOMMENDATION requires evidence and never chooses solely by size or version; Unknown and NotAnalyzed findings remain non-blocking. Applying a resolution disables only selected mods involved in the confirmed conflict or their selected required dependents through the existing disable/deployment path and checks remaining conflicts after completion. NIC NIE RÓB preserves configuration. Conflict details use the existing notification popup; the full visual decision screen remains scheduled for Relay 12.5.

Before disabling mods, conflict resolution rechecks the saved mod and dependency graph snapshot without relying on the short-lived mod cache, and rejects unrelated selections. An uncertain conflict between remaining active mods is not reported as verified. Immediate service verification covers conflicts only; dependency and load-order synchronization remains separate.

Recommendations count resolved required direct and indirect dependents, excluding optional dependencies. They require a confirmed active conflict and current, complete dependency evidence; a missing or unreadable graph is reported rather than interpreted as zero dependents. A proposed plan only disables candidates in a confirmed conflict with the mod being kept.

Applying a conflict plan is blocked when active dependency evidence is incomplete or stale, or when an active required dependent is not among the selected mods. Selected dependents are disabled first; successful state changes are persisted, and failures trigger reverse-order restoration with explicit incomplete-rollback diagnostics. The service's immediate verification checks remaining conflicts; dependency and load-order synchronization remains a separate step.

## Conflict system integration (Relay 12.5)

Relay 12.5 replaces the notification-only conflict sketch with a central decision modal based on the existing Liquid Glass, Neon Orange and Dynamic Push surfaces. The modal lists every conflicting mod with its identity and version, shows a green check or red cross for the selected state and exposes PROPONOWANE only for evidence-backed candidates. ZASTOSUJ uses the existing conflict plan and reverse-order rollback; NIC NIE RÓB closes the decision without changing mod state. Confirmed conflict findings contribute to the red Mod Compatibility state, while potential findings contribute a yellow warning without an automatic incompatibility classification.

## Game file backups

Relay 9.0 creates `%AppData%\Relay\Backups` automatically and maintains a persistent folder for each game, for example `%AppData%\Relay\Backups\Subnautica 2`. Before a mod replaces an existing game file, Relay copies only that file while preserving its path relative to the game folder. New files and unrelated game files are not copied.

Each original is stored once and is never replaced by later mod deployments. Relay verifies the copied bytes with SHA-256 before continuing; if a backup cannot be created or verified, deployment stops. These are independent file copies, not hardlinks. Per-mod rollback backups reuse their paths across restarts rather than creating another copy each time. Removing a game from the library does not remove its backups.

Mod installation is journaled in `relay.db` before each game-file change. Files are staged and hash-checked before being moved into place; on failure Relay rolls back in reverse order. Interrupted transactions are recovered at startup before Background Verification. If the pre-install content differs from the permanent original backup, Relay keeps a separate copy keyed by SHA-256 within that transaction. Relay removes these copies after completion or verified rollback and retries interrupted cleanup on startup. Unexpected user/game changes are preserved and reported instead of overwritten.

## Mod configuration saves

The configuration service stores separate JSON saves under `%AppData%\Relay\Restore\<game-id>`. Each save records mod IDs, versions, active states, creation time, and archive SHA-256 fingerprints; it references the permanent mod warehouse and never duplicates mod files. Restore checks that saved mods and versions remain available, archive and deployment integrity, and current clean SHIELD results before changing active states. Changes use the existing deployment and rollback paths; unsafe or incomplete rollback is reported. The service has no UI yet and keeps the snapshot contract separate for future profile support.

Background Verification runs after startup recovery and every 15 minutes. It checks active deployment records and files, disabled-mod leftovers, hardlinks/copies, and game-backup manifests without repairing files or changing mod status. Running games, pending Safe Scan recovery, and games with an install, CHECK or Safe Scan operation in progress are skipped. Backup and deployment integrity checks recompute SHA-256 even when file size and timestamp are unchanged. Problems appear as deduplicated notifications, with no progress UI or Relay Engine animation. Orphaned deployment records can be recovered only after user confirmation; Relay restores a verified original backup only when the deployed file still matches its recorded SHA-256, and blocks recovery when ownership or backup integrity cannot be confirmed.

The notification badge counts unread notifications. Session notifications are marked read when opened or ignored; dependency notifications require the explicit acknowledgement described above. Ignored entries remain in the list.

Relay Shield 8.1 uses the existing Microsoft Defender integration before storing a new mod. It checks the original archive, safely extracts supported archives to an isolated temporary folder with Zip Slip and ZIP Bomb limits, scans the extracted folder, and records real Defender results. Threats, quarantine, unavailable Defender, interrupted scans and inconclusive outcomes prevent import. Temporary extraction files are removed after the check.
Shield history and per-game, per-mod results are persisted in `%AppData%\Relay\Shield\shield.db`, including scans of imports that are blocked. Relay creates the Shield folder automatically, migrates existing `RelayShieldScans` records from `relay.db` once and does not store scanned or infected archives inside the Shield folder. Unscoped legacy archive results can be reused only when the game and mod warehouse manifests identify their owner, the current content matches and there are no unscanned working files. The ring refreshes on game selection and file changes; changed archives or working files invalidate their previous results.
SHIELD does not accept a clean result if the target changes during scanning. CHECK requires a current clean result before repairing a deployment. Managed loader deployment holds read-only handles to working files during the scan, verifies the file set again, and checks the staged copies against the verified hashes. On Windows, protected extraction, deployment and restore operations hold handles to parent directories during writes. A loader update drops retired registry entries only for files Relay never replaced or files that are already absent. If a retired file deployed by Relay still exists, the previous deployment must be withdrawn first.
The SCAN button starts a Safe Scan for the selected game's permanent mod warehouse. Active deployments are temporarily withdrawn through the existing deployment registry, every stored archive and its nonempty working folder are scanned, and only previously active mods with clean, unchanged results are restored. Threatened or unverified mods remain undeployed. Relay refuses Safe Scan while the game is running and persists recovery state in `shield.db` for interrupted or crashed sessions.
When withdrawal cannot be confirmed, recovery leaves the session open and reports it rather than claiming that files were withdrawn. A deployment recorded as `UNCHANGED` is not treated as safely withdrawn, because its original game file must be preserved. CHECK and a new Safe Scan are held until the pending state is investigated; no game files are automatically overwritten to clear it.

GlassUI adds animated, cloud-inspired lighting and neon ribbons, translucent gradient surfaces, a translucent Navi, a broader Engine hover halo, wider-spaced game cards and horizontally arranged settings categories. The background blurs behind game options, modals and expanded Navi. The existing animation, halo and shadow preferences remain available. Translucent panels are an approximation of glass and do not provide independent real-time backdrop blur.

## Run and test

Install the stable .NET 10 SDK. The repository's `global.json` selects .NET 10 and rolls forward to a newer installed .NET 10 feature band when available.

```powershell
dotnet build Relay.sln
dotnet test Relay.sln
dotnet run --project Relay.App\Relay.App.csproj
```

In VS Code, the C# and C# Dev Kit extensions are recommended for C# editing and debugging, Avalonia for VSCode for AXAML editing, and SQLite for browsing the local database. These are listed in `.vscode/extensions.json`.

## Scope

Relay 0.3 includes the persistent game library, user-selected folder/EXE detection, local icon storage, game editing/removal, location validation, Navi, QuickNav, and Relay Engine status feedback for actual library operations.

QuickNav skips mod-restart confirmation dialogs; restarting still requires confirmation and navigation never reverses data operations.

Mod selection imports only archives after the Defender Shield check passes. A clean extracted tree can become the mod's work directory only after its post-scan SHA-256 is verified, avoiding an extra extraction and repeat scan. Batch imports save all selected archives before attempting activation, so batch-provided dependencies are available to preflight. Activation still requires the existing game, dependency, conflict, backup and deployment checks; failures leave the mod inactive. Mod installation uses the persistent rollback and startup-recovery journal described above. Loader checks cover BepInEx and MelonLoader runtime and architecture compatibility where static metadata supports it. VirusTotal integration and automatic mod discovery are not implemented. Relay never automatically launches executables supplied by mods.

The 16.4 UI smoke check captured the empty main window at 1920×1080, 2560×1440, 3440×1440 and 5120×1440, plus the Add Game modal at 1920×1080, using isolated test data. The current packaged app also launched directly in a 1080×720 window with empty isolated data; its SQLite integrity checks passed. No obvious clipping was visible in those captures. These were window-size checks on one host, not separate DPI-scale tests; populated libraries, other dialogs, popup/halo states and all settings reference controls remain unverified.

See [ROADMAP.md](ROADMAP.md) for planned stages and [CHANGELOG.md](CHANGELOG.md) for release notes.
