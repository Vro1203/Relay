# Changelog

## Unreleased
- NAVI actions now reuse the shared Liquid Glass/Dynamic Push template, with a stationary neon-orange outline and glow around the moving button face. Existing navigation commands and button layout remain unchanged.
- Added a shared animated orange vector grid to Relay dialogs and the notification popup. The grid stays inside the rounded frame, stops when hidden and respects the animation setting. Grid lines use layered neon strokes, and dialog edges use the same all-around neon-orange halo as the game-card three-dot menu, without extra inner frames or edge highlights.
- Game add/edit, mod add and SORT dialog actions now use shared glossy neon pill buttons with vector icons: orange for actions and red for back/decline, keeping Dynamic Push. POSORTUJ remains disabled because Relay does not force load order.
- Relay 11.10 Round II: prevented false 100% compatibility and confirmed SORT issues from stale or partial metadata. An unrelated confirmed SORT issue no longer resolves an alert whose evidence is incomplete. CHECK reports early failures and requires a current clean SHIELD result before redeploying.
- Bound managed loader deployment to scanned content and verified staged bytes. On Windows, held scan file handles and protected write directory handles against concurrent changes. Loader updates remove only safe retired registry entries; live files deployed by Relay still require withdrawal.
- Restored verified pre-install content on rollback without replacing the original backup. Release temporary transaction copies on completion or verified rollback; keep blocked recovery data. Background integrity verification rehashes files despite unchanged size and timestamps.
- Fixed notification bell/badge backdrop blur for Navi and modal overlays. Notification actions now use compact Liquid Glass/Dynamic Push buttons with readable labels: blue for normal actions, green for verified deployment repair/confirmation, and red for dangerous threat-restoration actions.
- Redesigned notifications with a neon-orange frame, separate blue inspect/red read-only ignore actions, useful structured explanations and expandable source diagnostics. Preserved real problem history, marked inactive findings as historical and removed the center glass capsule only from notification buttons. SHIELD warnings without mod metadata retain safety advice without inventing Defender evidence.
- Added Relay 11.9 System Integration synchronization: per-game operation locking now coordinates import, activation, loader installation, disable/delete, Safe Scan, CHECK, SORT, restore and recovery. Mod operations refresh identity, graph-backed CHECK, load order, compatibility and deduplicated notifications; restore validates planned active states and SHIELD/archive integrity before deployment and rolls back to the prior state on failure. Background Verification remains asynchronous and read-only and skips running or busy games and pending Safe Scan recovery.
- Activated the existing Mod Compatibility ring with per-game saved results, actual CHECK progress, animated blue/yellow/red/gray states and a three-pulse alert for newly confirmed incompatibilities. The score counts each positively verified active mod once, excludes optional absence from failures, and rejects stale or Unknown evidence. Background Verification can update the in-session result only; it does not persist CHECK or compatibility results.
- Added a SORT control to the mod library that refreshes the selected game's predicted load order and opens a central Liquid Glass issue dialog. Actual loader ordering is not observable or changeable through a documented mechanism, so POSORTUJ remains disabled; no mod files or loader configuration are altered.
- Added Relay 11.7 per-game predicted mod load order for supported GE and UN dependency declarations, including required and available optional dependencies, documented load-before constraints and MelonLoader priorities. Relay does not observe or modify actual loader order.
- Fixed Relay 11.10 SORT to distinguish unnecessary sorting, insufficient evidence, unsupported loaders and confirmed ordering problems. Removed legacy alerts about insufficient evidence without deleting confirmed ordering alerts.
- Fixed dependency analysis states: supported empty manifests now mean `NoDependencies`, absent unsupported metadata means `Unknown`, and parse failures/partial results stay actionable without producing false missing-dependency findings. Legacy `NotAnalyzed`/interrupted `Analyzing` snapshots are refreshed through existing CHECK flows. Incomplete results preserve prior alerts; only a conclusive recheck can resolve them. UE `.uplugin` identity remains available while unsupported UE dependency declarations remain Unknown.
- Fixed false dependency alerts for mods with no confirmed declarations. CHECK retains the `Unknown` analysis record without treating it as a detected problem. Startup removes legacy informational `NotAnalyzed`, `Analyzing` and `Unknown` analysis alerts, including those previously marked resolved, without deleting genuine history or actionable diagnostics.
- Added Relay 11.6 dependency protection: confirmed unsatisfied required dependencies and supported version mismatches block activation before deployment; active transitive dependents are listed for confirmation before disabling/deleting a provider. Dependents are disabled deepest-first, only the selected mod is removed, and failed operations restore the prior deployment state in reverse order. New operation messages use the existing notification panel, with graph-backed CHECK refresh after completion.
- Added Relay 11.5.1 persistent dependency notifications to the existing panel, including severity, details, optional and uncertain findings, read acknowledgement and confirmed resolution updates. CHECK and background evaluation deduplicate findings; background evaluation changes only the notification registry and skips running/busy games and pending Safe Scan recovery.
- Fixed Dependency CHECK analysis labels, optional traversal, self-reference alerts, mod-version persistence, manually installed Unity loader inspection, changed-problem notification deduplication and stale-result handling. CHECK rejects results if its game, mod, graph or deployment registry snapshot changes during evaluation; unsupported version and Unreal dependency evidence remains Unknown.
- Safe Scan now refuses to treat pre-existing `UNCHANGED` deployments as withdrawn, preserves and reports incomplete or failed withdrawals instead of falsely marking them complete, and prevents CHECK or another Safe Scan while recovery remains pending.
- Added Relay 11.5 Dependency CHECK to the existing mod CHECK: refreshes stale identity data, preserves active deployment verification/repair, then evaluates direct/transitive dependency presence, activity, verified deployment and supported version constraints for every game mod. Per-game/per-mod results are stored transactionally in SQLite and invalidated by game/mod updates; active-mod problems receive deduplicated notifications. Cycles are recorded without failing CHECK, optional absence is not a problem, and incompatibilities use `Conflict`. No activation blocking, downloads, load-order changes or UI were added; UE dependency declarations remain unavailable and are reported Unknown.
- Added Relay 11.4's per-game directed dependency graph and direct/transitive dependency and dependent queries. A per-source SQLite registry is synchronized transactionally with identity snapshots and backfilled on startup; unchanged declarations are not rewritten. The graph keeps source/version/hash/timestamp provenance, resolves only unique typed identifiers, preserves missing/ambiguous targets, reports cycles, and retains incoming declarations after target removal. No dependency resolution, blocking, downloading, load-order changes or UI were added.
- Added Relay 11.3 Unity dependency declaration analysis: statically reads BepInEx 5/6 and MelonLoader metadata, reuses the Thunderstore package dependency parser, and stores typed declarations, source and version semantics in the existing identity snapshot. Framework, Unity/game and package-local assembly references are filtered; no code is executed and no dependencies are resolved, downloads/blocks occur, load order changes or UI are added.
- Added Relay 11.1 Godot dependency declaration analysis: reads manifest declarations from working folders and supported archives, stores relationship type, source, confidence and version requirements in the existing identity snapshot, and keeps Thunderstore package IDs separate from Godot mod IDs. Empty, missing and malformed manifests remain distinct; duplicates, conflicts and self-references are reported. Analysis is static and does not resolve dependencies, alter load order, block or download mods, or add UI.
- Added Relay 11.0 Mod Identity Core: persists stable per-mod identity snapshots and contained plugin identities, recognizes Godot/Thunderstore manifests, Unreal `.uplugin` and Unity BepInEx/MelonLoader metadata through static PE inspection, and reports confidence/provenance without executing mod code. Identity refreshes on import, changed archive/working content and CHECK; Background Verification only flags stale identity. Legacy `Mod.Id` values are preserved during SQLite migration; no dependency, load-order, conflict or UI features were added.
- Added managed BepInEx 5/6 and MelonLoader integration for Unity mods: selects official GitHub releases for confirmed Unity runtime and architecture, verifies and caches packages under `%APPDATA%\Relay\Loaders`, scans with SHIELD, and requires user confirmation before installation or exact-file replacement. Deployment uses the existing BACKUP, FILE REGISTRY, ROLLBACK, Safe Scan recovery and CHECK flows; no loader runs automatically and simultaneous loaders are blocked.
- Added conservative Unity mod recognition from archive layouts, JSON manifests and static DLL references: reports the required loader, game/runtime compatibility and resolved install directories, while conflicting or missing evidence remains Unknown. Analysis never executes mod files and routes imports through the existing BepInEx/MelonLoader inspectors.
- Added BepInEx 5/6 detection and mod support: statically inspects DLL metadata, runtime, architecture and loader files; preserves plugin, patcher and config paths through SHIELD, transactional BACKUP/ROLLBACK and CHECK.
- Added Unity Update 10 detection with independent UN scoring from PE imports/signatures, verified UnityPlayer.dll and Unity file/folder evidence. Recognition reports Mono/IL2CPP, x86/x64 and Unity versions, preserves UE/GE independence and excludes launchers, crash handlers and mod folders.
- Added a basic Unity mod-library entry and target selection for Managed or il2cpp_data directories.
- Added a profile-ready mod configuration service with per-game JSON saves under `%APPDATA%\Relay\Restore`. Saves capture mod IDs, versions, active states, creation time and archive fingerprints without copying mod archives; restore checks availability, content integrity and current clean SHIELD results, then applies reversible activation changes.
- Added persistent transactional mod-install journals with staged deployment, reverse-order rollback and startup recovery before Background Verification. Recovery restores only SHA-256-verified backups when the destination still matches the transaction; unknown user/game changes are preserved and reported. Install failures use the persistent red Relay Engine alert until the notification is opened.
- Added silent, read-only Background Verification after startup recovery and every 15 minutes. It checks required backups, active and disabled deployments, hardlinks and copied files, skips running or busy games, avoids rehashing unchanged files, and reports deduplicated problems without repairing files or changing mod statuses.
- Fixed duplicate startup warnings for orphaned deployment records and restored files from disabled mods. Added user-confirmed orphan recovery that restores only a verified original backup when the current deployed SHA-256 matches; modified files and missing/corrupt backups remain untouched and are reported.
- Added Relay 9.0 persistent per-game original-file backups under `%APPDATA%\Relay\Backups`. Relay copies only files that a deployment is about to overwrite, verifies each copy with SHA-256, never overwrites an existing original backup, and blocks deployment if backup creation or verification fails.
- Reused stable per-mod rollback backup paths across restarts to prevent backup accumulation. Backup game folders are created when games are added or loaded, and remain when a game is removed from the library.
- Fixed Defender event correlation to resolve threat names by ThreatID, parse PowerShell timestamps and quarantine status, and match exact target paths. An unreadable or removed scan target is no longer treated as clean without a matching Defender detection.
- Safe Scan now blocks while the game is running or its state cannot be verified, preserves interrupted recovery state, and reports corrupt recovery data instead of silently treating it as empty.
- Persisted per-game Virus Scan outcomes in Shield, restored the selected game's clean-mod percentage and invalidated results when archives or working files change. Missing current results show `BRAK DANYCH`.
- Safe Scan now also scans nonempty working folders and verifies content hashes before restoring clean deployments.
- Added Safe Scan to the SCAN button: withdraws active deployments, scans every selected game's permanent warehouse archive, restores only previously active clean mods and leaves threats/errors undeployed with persistent recovery state.
- Added persistent Relay Shield storage under `%AppData%\Relay\Shield\shield.db`, with automatic migration of existing scan history from `relay.db` and no copy of infected or scanned files.
- Fixed missing Steam artwork AppIDs: games such as Buckshot Roulette are matched by exact catalog name on startup and existing records are repaired without changing icons or install folders.
- Added Relay 8.1 Defender-backed mod import gating: every selected archive is scanned before permanent storage, then safely extracted to an isolated temporary folder and scanned again.
- Added the Relay Shield threat response: Relay Engine flashes red three times, stays red with a white exclamation and adds a notification.
- Added expandable Relay Shield notifications with real threat details, quarantine/restore availability and a manual Windows Protection History confirmation flow.
- Fixed Defender result correlation: Relay now combines MpCmdRun output with recent Get-MpThreatDetection entries, preventing missed threats after realtime cleaning or short-lived MpCmdRun output.
- Added Zip Slip and archive-bomb extraction limits and automatic temporary-folder cleanup for Shield import checks.
- Blocking Shield states now stop import before warehouse storage or deployment; threat, unavailable, interrupted and inconclusive results are recorded as real scan outcomes.
- Added Relay 7.1 Hardlink Deployment for permanent Mods storage, with copy fallback, mutable-file protection, backups and rollback.
- Fixed mod reset: preserves the existing mod ID and warehouse archive, clears deployment state and never reimports or duplicates the mod.
- Added the compact orange re-deployment check button and active-mod deployment verification with real hardlink/copy recovery.
- Fixed Relay startup order: Avalonia desktop lifetime now starts before database and library initialization.
- Added Relay 7.0 permanent Mods warehouse under per-user AppData, with stable game/mod folders, migration, unique IDs and duplicate-safe archive storage.
- Fixed startup blocking: engine scans now run asynchronously after the application window initializes.
- Added Godot 6.1 EXE Scan for validated PE executables, embedded PCK validation and Godot 3.x/4.x signatures; existing fallback scoring remains available.
- Added a mod-library-only Virus Scan and Mod Compatibility visual preview with decorative rings and no fabricated results.

## 6.0 — Unreal EXE Scan
- Added EXE Finder with prioritized Shipping/Win64/Win32/root/subfolder candidates and PE validation.
- Added fragment-based EXE Scan 1.0 for ASCII/UTF-16 Unreal signatures, exact release versions and once-per-rule scoring.
- Retained the existing file/folder UE point system as automatic fallback.
- Cached detected executable locations and invalidated engine cache when executable metadata changes.
- Analysis remains read-only and never launches or modifies game files.

## 5.1 — Godot Modding
- Opened the mod library for GE-tagged games while retaining the existing UE mod installer.
- Added Godot 3.x/4.x mod profiles, PCK support, ZIP/RAR/7Z transport extraction and `mods-unpacked`/`manifest.json` recognition.
- Added WBUDOWANY, ZEWNĘTRZNY and BRAK POTWIERDZENIA loader states, including loader signatures inside game PCK packages.
- Added a Brotato profile for supported Godot 3.x platforms with the integrated loader; no separate ModLoader.pck is required.
- Preserved valid mod ZIP archives instead of unpacking their contents and kept original game PCK files untouched.
- Added Godot Mod Loader detection, missing-loader warnings and verified installation locations.
- PCK packages and transport archives remain reversible; original PCK files are never overwritten by mod PCK installations.
- Connected mod import, install and disable operations to real Relay Engine states.

## 5.0 — Godot Engine Detection
- Added independent Godot 3.x/4.x engine scoring alongside Unreal Engine detection.
- Added GE tagging for unambiguous Godot recognition and retained Unknown Engine for weak or ambiguous evidence.
- Added structural GDPC PCK validation, embedded PCK scanning, Godot project/folder rules and Deep Scan markers.
- Added cached engine-detection results and explicit exclusion of mod, backup and external-tool folders.

## 0.3.5 — GlassUI (in progress)
- Added asynchronously cached Steam Library Hero artwork to the mod library, with official Steam Store screenshot fallback, faded and softly blurred edges, and a 400 ms appearance transition.
- Added a UE-only mod library with game-specific cards, live search, ZIP/RAR/7Z import, PAK/IoStore/SIG detection, real install/disable actions and SQLite persistence.
- Fixed nested archive import: Relay recursively opens nested ZIP/RAR/7Z packages and detects PAK with UCAS/UTOC as an IoStore Mod.
- Added mod three-dot options with delete and restart confirmation dialogs; mod errors now keep diagnostics and SQLite status persistence.
- Improved UE detection for recursive Content/Paks and Binaries/Win64 scans, shipping EXE strings/FileVersionInfo, UE4.27 markers and PAK footer signatures; saved games are reanalyzed on startup.
- Updated mod states, enable/disable controls, three-dot menus and game/mod hover polish.
- Fixed repeated mod installation backup collisions; existing error records with a stored archive are reset to NIEZAINSTALOWANY when the mod library is opened.
- Added live running-game detection: an active mod button turns green while the selected game's process is running and returns to amber when the game closes.
- Added UE CP 1.0 engine scoring: UE/NK badges replace the gear placeholder, results and detected engine name are persisted in SQLite, and existing game entries are rescanned without modifying game files.
- Blur the animated background independently whenever a game menu, modal, or Navi blurs the interface; replace the old backdrop with animated cloud-inspired lighting and neon ribbons.
- Soften the shadows beneath game options and modal dialogs.
- Keep Avalonia's Windows UI on the STA startup thread when loading saved settings, and report icon picker failures in the editor.
- Simplified the game menu to editing, opening the installation folder, and removing the library entry; icon and location changes remain available through editing.
- Refreshed translucent glass-inspired settings, Navi, navigation and window controls, added animated neon waves and blurred the background when Navi expands.
- Added animated ambient lighting, translucent navigation and settings surfaces, vector window/history controls, and a compact labeled Navi.
- Enlarged and repositioned Relay Engine, strengthened its hover halo, spaced game cards, and added a brighter card hover outline.
- Added background download and local caching of official Steam header images for games with a Steam catalog ID; custom icons remain untouched.
- Reorganized settings categories horizontally and restyled existing functional preferences as accessible switches.
- Visual QA covered the library, two Steam banners, Engine hover, Navi and settings at one desktop size. Independent backdrop blur for each glass surface, the remaining mockup settings controls, and exhaustive DPI/ultrawide validation remain outstanding.

## 0.3.1 — Interface Overhaul & Smart Catalog
- Added cancellable, debounced Steam name search, in-memory query and artwork caches, catalog artwork, and available release years in suggestions.
- Selecting a Steam result supplies its catalog ID and name, downloads official artwork when available, and attempts installation lookup across Steam libraries.
- Kept folder-only import and manual entry available when Steam or its metadata is unavailable.
- Replaced native list selection styling with an orange-highlighted suggestion row and retained keyboard navigation.
- Refined responsive library sizing, popup placement, modal presentation, QuickNav layering, Navi shadow, and Relay Engine halo.
- Verified the solution build, automated tests, and the live add-game catalog flow at the available desktop size. DPI, ultrawide layouts, and every popup/halo state were not exhaustively visually verified.
- Steam is the only supported live catalog and catalog-ID-based local-install lookup source in this release; existing path detection retains supported local Steam/Epic/GOG manifest handling. Epic/GOG catalog integration remains future work.

## 0.3.0 — Game Library Engine
- Replaced the sample game cards with an empty-by-default library persisted in SQLite.
- Added user-selected folder and EXE inspection, game/platform/version suggestions, Steam/Epic/GOG manifest parsing, and local icon storage.
- Added custom icon selection, game editing, folder opening, duplicate-location validation, missing-location warnings, and safe removal of library entries.
- Added the three-dot game options menu, focused-card treatment, and folder/EXE drag-and-drop.
- Connected Relay Engine state to game detection, path validation, icon acquisition, and database saves; added database and icon folder shortcuts in settings.
- Preserved the mod picker as a non-importing preview; no mod installation, archive extraction, VirusTotal scanning, or compatibility checks were added.

## 0.2.0 — Interface & Navigation
- Replaced the foundation placeholder screens with the responsive game library and full-screen settings experience.
- Added hover Navi, QuickNav browser-style UI history, modal game entry and mod file previews, and settings categories with persisted preferences.
- Added original local game-card icon artwork and orange-and-black Liquid Glass-inspired styling.
- Added a global Relay Engine dial with state colors, hover halo, completion stroke reveal, and a double-click-only simulated progress demonstration.

## 0.1.0 — Foundation
- Created the modular Relay solution and Avalonia desktop shell.
- Added orange-and-black styling, Dynamic Push button behavior, and three-screen navigation.
- Added Core models and service contracts, SQLite schema initialization, JSON settings storage, AppData paths, file logging, error handling, and asynchronous task execution.
- Added initial infrastructure tests and project documentation.
