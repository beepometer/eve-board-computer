# Optional modules and cross-checks

Build the projects in this directory separately from `EveBoardComputer.sln`.

- [`modules/example`](modules/example) is an example extension. It announces its startup, keeps a start count and announces system changes.
- [`crosscheck/`](crosscheck) contains developer tools that compare the fitting engine with Pyfa and refine.

## Build a module

Create a .NET class library with a public, concrete `IOptionalModule` implementation and a
parameterless constructor. Reference [`EveBoardComputer.Modules.Abstractions`](../src/EveBoardComputer.Modules.Abstractions)
with `Private="false" ExcludeAssets="runtime"` to share the app's copy of the API at runtime.
Bundle any other dependencies in the module folder. Each module runs in its own load context
for the life of the host process.

The app loads modules built for the same API major version and the same or an older minor
version. The abstractions assembly version records the API version. Rebuild modules from
API 1.0 against API 2.0.

`IModuleHost` provides `Log`, `Announce` and `Report`, read-only `Pilot` and `Fight` snapshots,
and the module's `Folder` and `Settings`. Settings are stored in `settings.json` in the
module folder. `RunAsync` receives a cancellation token for host shutdown.

## Install and approve

1. Copy the DLL and its dependencies to the matching folder in the app's data directory,
   for example `%LOCALAPPDATA%\EVE Board Computer\modules\Example\Example.dll`.
   Run [`build.ps1`](modules/example/build.ps1) from the example to build and install it.
2. In **Settings → Diagnostics → Modules**, choose **Approve** beside the module.
3. Turn on **Enable on restart** and restart the app.

Approval covers the SHA-256 fingerprint of the DLLs in the module folder. Approve the
module again when a DLL changes. Use **Revoke** to remove its approval. The tray and
`--computer` load approved modules at startup when enabled.
