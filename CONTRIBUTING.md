# Contributing

## Game client

Use CCP's official ESI for in-game features such as setting and updating waypoints. Use the game's own log files, pilot-copied scans and public community data for evidence. Input automation, reading game memory and screen scraping are outside this repository's scope.

`optional/` contains the example extension and cross-checks for Pyfa and refine. See [Optional modules](optional/README.md).

## UI and evidence

- "No excessive descriptions, meta-comments and disclaimers. Good UI uses text only when it's needed and there is no way to communicate via UI." Use layout, state, color, icons and controls. Labels are short nouns or verbs.
- Show the evidence and its coverage. A quiet feed cannot certify a route, and an inferred attempt cannot confirm tackle. Label estimates and leave totals blank when the underlying data is incomplete.

## Development

- Windows, .NET 10 SDK. `dotnet build EveBoardComputer.sln` and `dotnet test EveBoardComputer.sln`.
- macOS, .NET 10 SDK. `~/.dotnet/dotnet build EveBoardComputer.sln` and `~/.dotnet/dotnet test EveBoardComputer.sln --no-build --filter 'Platform!=Windows'`.
- For static-data integration tests, set `EVEBC_SDE_ZIP` to the SDE zip, `EVEBC_WORMHOLES_CSV` to `system_static.csv` and `EVEBC_WORMHOLES_DIR` to the wormhole tables folder. The app downloads these into its data root. Tests with missing fixtures are skipped. See `tests/EveBoardComputer.Tests/TestData.cs`.
- On macOS, download the pinned CI fixtures and run tests with `bash .github/scripts/Get-TestData.sh ~/.dotnet/dotnet test --filter 'Platform!=Windows'`. Use `--sde-only` before the command for fitting-reference tests.

## App modes

Open the executable on Windows, the app in Finder or the application menu entry on Linux to show the board. Closing the window leaves the engine and status icon running. Launch again to reveal the window, or choose **Quit** to exit.

- `--desktop` opens the board explicitly, including from a source build.
- `--mcp` and redirected standard input select MCP over stdio. Windows MCP clients can use the adjacent `eve-board-computer-mcp.exe`.
- `--computer` runs the headless engine. MCP connects to the active engine or starts `--computer --on-demand`. That engine yields when the board starts.
- `--pair-phone` requests a one-time PIN from the running engine.

## Desktop development

Build pages in `Desktop/` and register destinations in `BoardWindow.Navigate`. Use `BoardControls` for shared controls, colours and typography. The regular window is 888 × 608 logical units and the minimum is 868 × 512. Use `BoardData` for the followed pilot, engine clock and cached observations. Project evidence into records, keep missing observations nullable and bind actions to the pilot and object IDs. Cancel pending work when the page closes and discard results for an earlier pilot or selection.

Tables keep keyboard selection and scroll position across refreshes. Sort by numeric engine values and reserve complete row slots. Hand trips to Route with `BoardWindow.OpenRoute`. A haul retains its quote, tax pilot, hubs, item, quantity and saved plan. Changing waypoints requires confirmation.

Keep system integration behind the desktop interfaces. The Windows adapters in `Setup/` handle the Run key, clipboard ownership, global hotkeys and notifications. macOS uses the native bridge in `Setup/Mac/` for notifications and bundled login items. Linux uses D-Bus for notifications and an XDG entry for login. Missing notification actions fall back to the board banner.

## Screenshots

Use a fresh temporary `EVEBC_DATA` folder. Build sample states from `BoardSample`, `TradingSample` and the embedded WebUi demo. Pass the clock explicitly. Live windows and headless renders use the same pages.

- `--render-desktop <folder>` renders every case in `DesktopRender.Cases` with Skia and embedded Inter at scale 1. Linux needs Fontconfig. Include viewport, full-page and open-picker cases as appropriate. Add projection or interaction tests in `tests/EveBoardComputer.Tests/Desktop/` and inspect the affected PNGs.
- `--render-web <folder>` renders the phone board and pairing at 400 × 860 using headless Chrome, Chromium or Edge. Set `EVEBC_BROWSER` to the browser executable if needed. `--serve-web [minutes]` serves the same sample data on loopback and prints the URL.

## Reroute checks

Run the reroute replay tests with fake ESI and timed killfeed coverage.

```powershell
dotnet test EveBoardComputer.sln --filter FullyQualifiedName~RerouteTests
dotnet test EveBoardComputer.sln -c Release --filter FullyQualifiedName~ReleaseBuildHasNoCampFileHook
```

For a live check, set `EVEBC_ROUTE_CAMP_FILE` before starting the Debug board.

```powershell
$env:EVEBC_ROUTE_CAMP_FILE = Join-Path $env:TEMP 'evebc-route-camp.txt'
Start-Process .\src\EveBoardComputer\bin\Debug\net10.0\eve-board-computer.exe -ArgumentList '--desktop'
```

Follow an online pilot, enable **Route → Auto reroute**, and use **Set destination & watch** on a route with a bypass. Write the pilot ID and crossing number (1–3) into the file from the same PowerShell session. Use crossing 1 while docked. The simulated camp goes through the usual coverage and waypoint checks.

```powershell
# Substitute the pilot's character ID.
'90000001 1' | Set-Content -Encoding ascii $env:EVEBC_ROUTE_CAMP_FILE
```

Compare the path and jump count in EVE with Route Watch. Tap **Stop** and restart the board to verify that `eve_computer route` shows `stopped: true`.

## Code

- Tools live in `src/EveBoardComputer/Tools`, one file per area. Tool names start with `eve_`; character tools with `eve_me_`.
- Use `eve_computer` for live reads and `eve_computer_write` for settings, speech, route-watch changes, stopping auto reroute and accepting proposals. Set `ToolSafety` to match what a tool can change so MCP exposes accurate `readOnlyHint` and `destructiveHint` annotations.
- Keep results compact and filtered. A connected Assistant receives the tool output, which can include chat lines. ESI writes require EVE permission. MCP clients handle per-call approval using the tool hints.
- Check ESI routes against `https://esi.evetech.net/meta/openapi.json?compatibility_date=<date>` — routes change between compatibility dates.
- Respect third-party services: identify with the User-Agent, cache, and keep request rates low (zKillboard, EVE-Scout, Fuzzwork).
- Add a test for every bug fix. Prefer tests against the real SDE for game-rule logic.

## Pull requests

Keep pull requests focused and describe why the change is needed. Include before-and-after output for tool changes.
