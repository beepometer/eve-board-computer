# Optional: not part of EVE Board Computer releases

Everything in this folder is **outside the released app**. The release workflow and
`EveBoardComputer.sln` build only `src/` and `tests/`; nothing here is compiled, tested or
shipped with them.

Two kinds of things live here:

| Folder | What | Why it is here |
|---|---|---|
| `crosscheck/` | Scripts that compare the fitting engine with Pyfa (GPL) and refine (AGPL) | Bulky developer tooling with third-party licences; not needed to run the app |
| `modules/` | The template for optional modules the app can load at runtime | Shows how a module plugs in; nothing grey-area lives in this public repository |

## The line

The released app uses only clean methods: CCP's ESI API, the static data export, the log
files the game writes for players, what the pilot copies, a screenshot the pilot takes with one
key press, and public community data. It never automates input, never reads game memory and never
watches the game window.

A module marked **grey area** goes past that line (for example, reading part of the screen
continuously). Such modules are **not published here**: they live in a separate private
repository, so the public project, its releases and its CCP developer application stay on the
clean side. Building and enabling one is your own decision and risk under CCP's EULA, and even
those must never send input to the client, never read game memory, never modify the client,
and only ever *inform* the pilot.

## How modules work

- A module is a .NET class library that references **only**
  `src/EveBoardComputer.Modules.Abstractions` (a small `net10.0` library, no WinForms, no
  packages) and implements `EveBoardComputer.Modules.IOptionalModule`. Reference it with
  `Private="false" ExcludeAssets="runtime"`: the app shares its own copy at runtime. A module
  built against the app itself (`src/EveBoardComputer`, as before API 1.0) is refused.
- The module API is versioned: `ModuleApi.Version` is the abstractions' assembly version
  (major.minor). The app loads a module built for the same major and the same or an older minor;
  otherwise it says which version the module needs. Additions bump the minor, breaking changes the major.
- What the host offers (`IModuleHost`): `Announce` (speak/alert), `Report` (readings such as
  `ShipStateReading`; new reading kinds derive from `ModuleReading`, and an app that does not know
  a kind ignores it), `Log`, read-only snapshots of the followed pilot (`Pilot`) and of the fight
  (`Fight`), the module's own `Folder` and `Settings` (kept in `settings.json` in that folder).
  It gets no ESI tokens and no access to the app's settings.
- Each module DLL loads into its own collectible load context. It shares only the abstractions
  assembly and .NET's own libraries with the app; other libraries it needs ship as DLLs in its own
  folder. The app's own assembly and its packages are not available to it.
- Build it and copy the output to `%LOCALAPPDATA%\EVE Board Computer\modules\<Name>\<Name>.dll`
  (the folder name and the DLL name must match), plus any libraries it ships. `build.ps1` in each
  module does this.
- Approve it in the board computer window (Data page). Approval is by SHA-256: of the module DLL,
  or, when the folder holds more DLLs, of all of them together, so any changed file needs
  approving again. Switch on **Load optional modules** there and restart. Nothing is loaded while
  that switch is off.
- Modules load only in the board computer host (the tray or `--computer`), never in Claude's MCP process.
- A module that crashes is stopped and reported; the board computer keeps running.

## Modules

| Module | Status | Grey area |
|---|---|---|
| `modules/example` | Template: announces itself, keeps a start count in its settings, mentions system changes | no |
