# Contributing

Thanks for helping! A few ground rules keep EVE Board Computer safe and useful.

## The one hard rule
Nothing may automate the game client: no simulated input, no reading game memory, no screen scraping. Everything goes through CCP's ESI, the game's own log files, or public community data. This keeps users clear of CCP's EULA.

The one exception is `optional/`: it is never built into releases. It holds the template for optional modules that a pilot builds and enables themselves; grey-area modules are not published in this repository at all. Even those may never send input, read game memory or modify the client. Developer tooling with third-party licences (the Pyfa and refine cross-checks) lives there too. See `optional/README.md`.

## Development
- Windows, .NET 10 SDK. `dotnet build EveBoardComputer.sln` and `dotnet test EveBoardComputer.sln`.
- Integration tests use CCP's static data: set `EVEBC_SDE_ZIP` to the SDE zip (the app downloads it to `%LOCALAPPDATA%\EVE Board Computer\sde\sde.zip`). Without it those tests show as skipped (`[SdeFact]`, `[SdeTheory]`, `[WormholeFact]` in `tests/EveBoardComputer.Tests/TestData.cs`).

## App modes
- Double-click the executable to open the tray, or pass `--tray` to force tray mode.
- Use `--mcp` for MCP over stdio. An stdin pipe also selects MCP mode unless a mode flag is given.
- Use `--computer` to run the board computer without the tray. The tray or `--computer` hosts the engine and writes `computer.json`. The MCP process connects to that engine and starts it on demand if needed.

## Screenshots
Screenshots use sample data only (`Demo Pilot`, made-up fights, threats and contracts); never put a real pilot's data in them. Run these from a build, with `EVEBC_DATA` pointing at an empty temporary folder:
- Window pages: `eve-board-computer.exe --tray --render-ui <folder>`.
- Phone pages: `eve-board-computer.exe --tray --render-web <folder>` serves the phone dashboard with the answers in `src/EveBoardComputer/WebUi/Demo/demo.json` on a free localhost port and photographs Now, Intel, Inbox and pairing at 400×860 with headless Chrome or Edge (`EVEBC_BROWSER` picks another). `--tray --serve-web [minutes]` serves the same sample page for your own browser and prints its address.
- Keep checked-in images small. The README hero in `docs/images` combines `window-home.png` and `web-intel.png`.

## Code
- Tools live in `src/EveBoardComputer/Tools`, one file per area. Tool names start with `eve_`; character tools with `eve_me_`.
- Tools must return compact, filtered output. Never dump galaxy-wide ESI responses into a model's context.
- Check ESI routes against `https://esi.evetech.net/meta/openapi.json?compatibility_date=<date>` — routes change between compatibility dates.
- Respect third-party services: identify with the User-Agent, cache, and keep request rates low (zKillboard, EVE-Scout, Fuzzwork).
- Add a test for every bug fix. Prefer tests against the real SDE for game-rule logic.

## Pull requests
Small, focused PRs with a short description of the why. Include before/after output for tool changes.
