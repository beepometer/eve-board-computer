# Contributing

## Game client

Use CCP's ESI, the game's own log files, pilot-copied scans and public community data. Keep simulated input, game memory reads and screen scraping out of the app. In-game ESI actions require an explicit pilot request.

`optional/` is excluded from releases. It contains the module template and test cross-checks for Pyfa and refine. The same game-client rules apply to modules. See [Optional modules](optional/README.md).

## UI and evidence

- "No excessive descriptions, meta-comments and disclaimers. Good UI uses text only when it's needed and there is no way to communicate via UI." Use layout, state, color, icons and controls. Labels are short nouns or verbs.
- Show the evidence and its coverage. A quiet feed cannot certify a route, and a logged tackle attempt cannot confirm tackle. Label estimates and leave totals blank when the underlying data is incomplete.

## Development

- Windows, .NET 10 SDK. `dotnet build EveBoardComputer.sln` and `dotnet test EveBoardComputer.sln`.
- Integration tests use CCP's static data: set `EVEBC_SDE_ZIP` to the SDE zip (the app downloads it to `%LOCALAPPDATA%\EVE Board Computer\sde\sde.zip`). Without it those tests show as skipped (`[SdeFact]`, `[SdeTheory]`, `[WormholeFact]` in `tests/EveBoardComputer.Tests/TestData.cs`).

## App modes

- Double-click the executable to open the tray, or pass `--tray` to force tray mode.
- Use `--mcp` for MCP over stdio. An stdin pipe also selects MCP mode unless a mode flag is given.
- Use `--computer` to run the board computer without the tray. The tray or `--computer` hosts the engine and writes `computer.json`. The MCP process connects to that engine and starts it on demand if needed.

## Screenshots

Use sample data only. Run from a build with `EVEBC_DATA` pointing at an empty temporary folder.

- `eve-board-computer.exe --tray --render-ui <folder>` renders desktop screens.
- `eve-board-computer.exe --tray --render-web <folder>` renders phone Now, Intel, Inbox and pairing flows at 400×860 with sample data from `src/EveBoardComputer/WebUi/Demo/demo.json`. It uses headless Chrome or Edge. Set `EVEBC_BROWSER` to select a browser. `--tray --serve-web [minutes]` serves the same demo and prints its address.
- Add sample states and render cases for new screens. Check every affected PNG and save README images as optimized PNGs with a palette of up to 256 colors.

## Code

- Tools live in `src/EveBoardComputer/Tools`, one file per area. Tool names start with `eve_`; character tools with `eve_me_`.
- Use `eve_computer` for live reads and `eve_computer_write` for settings, speech, route-watch changes and accepting proposals. Set `ToolSafety` to match what a tool can change so MCP exposes accurate `readOnlyHint` and `destructiveHint` annotations.
- Keep results compact and filtered. A connected assistant receives the tool output, which can include chat lines. Mail, contact, fleet and calendar writes require the AI assistants opt-in and EVE permission.
- Check ESI routes against `https://esi.evetech.net/meta/openapi.json?compatibility_date=<date>` — routes change between compatibility dates.
- Respect third-party services: identify with the User-Agent, cache, and keep request rates low (zKillboard, EVE-Scout, Fuzzwork).
- Add a test for every bug fix. Prefer tests against the real SDE for game-rule logic.

## Pull requests

Keep pull requests focused and describe why the change is needed. Include before-and-after output for tool changes.
