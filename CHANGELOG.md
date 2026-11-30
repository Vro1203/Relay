# Changelog

## Unreleased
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
