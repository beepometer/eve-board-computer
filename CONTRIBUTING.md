# Contributing

Thanks for helping! A few ground rules keep EVE Board Computer safe and useful.

## The one hard rule
Nothing may automate the game client: no simulated input, no reading game memory, no screen scraping. Everything goes through CCP's ESI, the game's own log files, or public community data. This keeps users clear of CCP's EULA.

The one exception is `optional/`: it is never built into releases. It holds the template for optional modules that a pilot builds and enables themselves; grey-area modules are not published in this repository at all. Even those may never send input, read game memory or modify the client. Developer tooling with third-party licences (the Pyfa and refine cross-checks) lives there too. See `optional/README.md`.

## Development
- Windows, .NET 10 SDK. `dotnet build EveBoardComputer.sln` and `dotnet test EveBoardComputer.sln`.
- Integration tests use CCP's static data: set `EVEBC_SDE_ZIP` to the SDE zip (the app downloads it to `%LOCALAPPDATA%\EVE Board Computer\sde\sde.zip`). Without it those tests show as skipped (`[SdeFact]`, `[SdeTheory]`, `[WormholeFact]` in `tests/EveBoardComputer.Tests/TestData.cs`).
- Run a local build as the MCP server with `--mcp`, the tray with `--tray`, or the engine alone with `--computer`.

## Screenshots
The README pictures use sample data only (`Demo Pilot`, made-up fights, threats and contracts); never put a real pilot's data in them. Run these from a build, with `EVEBC_DATA` pointing at an empty temporary folder:
- Window pages: `eve-board-computer.exe --tray --render-ui <folder>`.
- Phone pages: `eve-board-computer.exe --tray --render-web <folder>` serves the web control center with the answers in `src/EveBoardComputer/WebUi/Demo/demo.json` on a free localhost port and photographs Bridge, Fight, Mission plan, Intel, Contracts and Trust at 400×860 with headless Chrome or Edge (`EVEBC_BROWSER` picks another). `--tray --serve-web [minutes]` serves the same sample page for your own browser and prints its address.
- Keep them small: the phone pictures in `docs/images` are reduced to 256 colours, e.g. with Pillow: `python -c "import sys; from PIL import Image; [Image.open(f).convert('RGB').quantize(256, method=Image.Quantize.FASTOCTREE, dither=Image.Dither.NONE).save(f, optimize=True) for f in sys.argv[1:]]" docs/images/web-*.png`.

## Code
- Tools live in `src/EveBoardComputer/Tools`, one file per area. Tool names start with `eve_`; character tools with `eve_me_`.
- Tools must return compact, filtered output. Never dump galaxy-wide ESI responses into a model's context.
- Check ESI routes against `https://esi.evetech.net/meta/openapi.json?compatibility_date=<date>` — routes change between compatibility dates.
- Respect third-party services: identify with the User-Agent, cache, and keep request rates low (zKillboard, EVE-Scout, Fuzzwork).
- Add a test for every bug fix. Prefer tests against the real SDE for game-rule logic.

## Pull requests
Small, focused PRs with a short description of the why. Include before/after output for tool changes.
