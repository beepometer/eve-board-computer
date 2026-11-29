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

- A module is a .NET class library that references `src/EveBoardComputer` and implements
  `EveBoardComputer.Modules.IOptionalModule` (`src/EveBoardComputer/Modules/OptionalModules.cs`).
- Build it and copy the output to `%LOCALAPPDATA%\EVE Board Computer\modules\<Name>\<Name>.dll`
  (the folder name and the DLL name must match). `build.ps1` in each module does this.
- Switch on **Load optional modules** in the board computer window (Data page) and restart.
  Nothing is loaded while that switch is off.
- A module can only speak through the board computer (`Announce`) and report readings
  (`Report`, e.g. a measured ship state). It gets no ESI tokens and no settings access.
- A module that crashes is stopped and reported; the board computer keeps running.

## Modules

| Module | Status | Grey area |
|---|---|---|
| `modules/example` | Template: announces itself once | no |
