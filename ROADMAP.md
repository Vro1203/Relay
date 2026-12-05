# Relay roadmap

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

## Later
- Add opt-in VirusTotal API v3 integration using user-provided secret storage and explicit scan states.
- Build future game profiles on the profile-ready configuration snapshot contract; define cross-game mod identity mapping and compatibility checks before adding profile UI.
- Keep future compatibility results scoped to the selected game's mod library.
- Add game/mod discovery only with explicit user consent and transparent results.
