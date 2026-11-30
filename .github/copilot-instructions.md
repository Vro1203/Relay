# Relay project instructions

## Product and architecture
- Relay is a desktop game-mod manager built with C#, .NET 10, Avalonia UI, AXAML, and MVVM.
- Keep the solution modular: `Relay.App` for the interface, `Relay.Core` for domain models and contracts, `Relay.Infrastructure` for persistence and integrations, `Relay.GameProfiles` for game-specific profile definitions, and `Relay.Tests` for automated tests.
- Keep UI code separate from application and infrastructure logic. Put cross-layer contracts in Core and wire implementations through dependency injection.
- Store user data under the operating system's per-user AppData directory.
- Run long-running and I/O operations asynchronously and support cancellation where applicable.

## Safety and product behavior
- Never fabricate scan results or present unimplemented operations as working.
- Never automatically execute executables supplied by mods.
- Protect original game files and design future installation operations to be reversible.
- Never hard-code API keys or secrets.
- Do not implement the mod installer, VirusTotal integration, or compatibility engine until a project stage explicitly calls for them.
- Catalog search and location selection are user-initiated. Do not select or run arbitrary executables as game icons.

## User experience
- Use Relay's orange-and-black visual identity, consistent spacing, rounded surfaces, and accessible contrast.
- Prefer fluid transitions and translucent surfaces where supported without making the application dependent on unsupported platform effects.
- GlassUI caches Steam header artwork under the per-user game icons directory; do not overwrite user-selected icons or modify game installations.
- Mod-library Steam hero artwork and official screenshot fallbacks are cached separately under per-user AppData and must not replace selected icons or modify game files.
- Engine detection must calculate UE and GE independently, exclude mod/backup/tool folders, validate PCK structure and embedded PCKs without loading full EXEs into memory, and cache results.
- Godot EXE Scan is primary for GE; file/folder PCK and project scoring remains the fallback. PE and embedded-PCK evidence must not regress UE detection.
- Keep icon and install-location changes in the game editor; the card menu contains edit, open installation folder, and remove from library.
- Interactive buttons should use the Dynamic Push treatment: visibly move down while pressed and smoothly return on release.
- Keep navigation and presentation in MVVM view models; keep views declarative in AXAML.
- Relay 7.0 uses `%APPDATA%\Relay\Mods` as the permanent source of mod archives. Game and mod folders are stable by ID and migrate/copy existing archives without overwriting them.
- Relay Shield stores scan history and security reports in `%APPDATA%\Relay\Shield\shield.db`; the Shield folder contains database and report metadata only, never scanned or infected mod files. Migrate existing compatible RelayShieldScans data instead of duplicating future writes.
- Safe Scan temporarily withdraws active deployments before scanning the selected game's complete permanent mod warehouse, blocks operation while the game is running, restores only clean previously active mods, and uses persistent `SafeScanSessions` recovery state for interrupted or crashed scans.
- Relay 0.3 stores real game-library records and copied game icons in per-user AppData. Reject missing install paths and duplicate locations; removing a game must never delete files from its install folder.
- Mod file selection and drag-and-drop remain a UI preview only; do not imply that mod files were imported, installed, scanned, or verified.
- Relay Engine progress must correspond to real game-library operations or be clearly identified as its double-click demonstration.
- The Virus Scan ring reflects persisted, current per-game Shield results: clean mods divided by all mods, with `BRAK DANYCH` when none have current results. Invalidate results when archive or working content changes; the compatibility ring remains a decorative preview.
- QuickNav history records interface state only; it must never undo domain/data operations.

## Engineering workflow
- Keep changes focused and preserve existing behavior.
- Add tests for behavior introduced or fixed; use existing test and build tooling.
- After each implementation stage, run `dotnet build` and the relevant `dotnet test` suite, then fix failures before considering the stage complete.
- Surface failures explicitly; do not silently substitute success-shaped defaults.
- Update README, roadmap, changelog, and these instructions when the project scope or conventions change.
