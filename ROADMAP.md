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
- Persists per-game, per-mod results and verifies content hashes on selection and file changes; the ring shows clean mods divided by all mods or `BRAK DANYCH` when none have current results.

## 0.4 — Mod catalog
- Persist mod metadata and user-selected archive sources without extracting or executing content.
- Add safe archive inspection, input validation, and honest scan/status presentation.
- Specify original-file backups and reversible change records before enabling deployment.

## 0.5 — Reversible deployment
- Implement a transactional, auditable installation pipeline with rollback.
- Add conflict visibility and recovery tests before exposing deployment controls.

## Later
- Add opt-in VirusTotal API v3 integration using user-provided secret storage and explicit scan states.
- Expand game-specific profiles and compatibility checks after their requirements and tests are defined.
- Keep future compatibility results scoped to the selected game's mod library.
- Add game/mod discovery only with explicit user consent and transparent results.
