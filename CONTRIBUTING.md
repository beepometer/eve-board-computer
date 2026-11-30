# Contributing

## Game client

Use CCP's official ESI for in-game features such as setting and updating waypoints. Use the game's own log files, pilot-copied scans and public community data for evidence. Keep simulated input, game memory reads and screen scraping out of the app.

`optional/` is excluded from releases. It contains the module template and test cross-checks for Pyfa and refine. The same game-client rules apply to modules. See [Optional modules](optional/README.md).

## UI and evidence

- "No excessive descriptions, meta-comments and disclaimers. Good UI uses text only when it's needed and there is no way to communicate via UI." Use layout, state, color, icons and controls. Labels are short nouns or verbs.
- Show the evidence and its coverage. A quiet feed cannot certify a route, and a logged tackle attempt cannot confirm tackle. Label estimates and leave totals blank when the underlying data is incomplete.

## Development

- Windows, .NET 10 SDK. `dotnet build EveBoardComputer.sln` and `dotnet test EveBoardComputer.sln`.
- Integration tests use CCP's static data: set `EVEBC_SDE_ZIP` to the SDE zip (the app downloads it to `%LOCALAPPDATA%\EVE Board Computer\sde\sde.zip`). Without it those tests show as skipped (`[SdeFact]`, `[SdeTheory]`, `[WormholeFact]` in `tests/EveBoardComputer.Tests/TestData.cs`).

## App modes

- Double-click the executable to open the tray, or pass `--tray` to force tray mode.
- Use `eve-board-computer-mcp.exe` for MCP over stdio. The build and publish output place it next to `eve-board-computer.exe`.
- Use `--computer` to run the board computer without the tray. The tray or `--computer` hosts the engine and writes `computer.json`. The MCP process connects to that engine and starts it on demand if needed.

## Screenshots

Use sample data only. Run from a build with `EVEBC_DATA` pointing at an empty temporary folder.

- `eve-board-computer.exe --tray --render-ui <folder>` renders desktop screens.
- `eve-board-computer.exe --tray --render-web <folder>` renders the phone board, gate evidence and pairing at 400×860 with sample data from `src/EveBoardComputer/WebUi/Demo/demo.json`. It uses headless Chrome or Edge. Set `EVEBC_BROWSER` to select a browser. `--tray --serve-web [minutes]` serves the same demo and prints its address.
- Add sample states and render cases for new screens. Check every affected PNG and save README images as optimized PNGs with a palette of up to 256 colors.

## Live reroute check

1. Restart the tray from PowerShell with the hidden demo input enabled.

   ```powershell
   $env:EVEBC_ROUTE_CAMP_FILE = Join-Path $env:TEMP 'evebc-route-camp.txt'
   Start-Process .\eve-board-computer.exe -ArgumentList '--tray'
   ```

2. Follow an online pilot. The pilot can be docked. Check **Settings → Alerts → Auto reroute**, then set a destination through **Route → Set destination & watch** or `eve_set_destination`. Pick a route with a bypass after the next hop and check the initial path and jump count in EVE.
3. From the same PowerShell session, substitute the followed pilot's character ID and write the jump count (2 or 3).

   ```powershell
   '90000001 2' | Set-Content -Encoding ascii $env:EVEBC_ROUTE_CAMP_FILE
   ```

4. The engine consumes the file and reroutes around the injected camp. Check the avoided gate and jump cost on Ship or Route, in the tray notification, or on the paired phone. Check that EVE and the watch show the same path and jumps with **Shorter**, **Safer**, and **Less secure**.
5. Tap **Stop**. Confirm the camp warning remains visible until it expires and the waypoints stay in place. Restart the tray and check that `eve_computer route` shows the same watch with `stopped: true`.

## Code

- Tools live in `src/EveBoardComputer/Tools`, one file per area. Tool names start with `eve_`; character tools with `eve_me_`.
- Use `eve_computer` for live reads and `eve_computer_write` for settings, speech, route-watch changes, stopping auto reroute and accepting proposals. Set `ToolSafety` to match what a tool can change so MCP exposes accurate `readOnlyHint` and `destructiveHint` annotations.
- Keep results compact and filtered. A connected Assistant receives the tool output, which can include chat lines. ESI writes require EVE permission. MCP clients handle per-call approval using the tool hints.
- Check ESI routes against `https://esi.evetech.net/meta/openapi.json?compatibility_date=<date>` — routes change between compatibility dates.
- Respect third-party services: identify with the User-Agent, cache, and keep request rates low (zKillboard, EVE-Scout, Fuzzwork).
- Add a test for every bug fix. Prefer tests against the real SDE for game-rule logic.

## Pull requests

Keep pull requests focused and describe why the change is needed. Include before-and-after output for tool changes.
