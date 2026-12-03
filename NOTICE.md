# Third-party notices

EVE Board Computer's source code is MIT-licensed (see [LICENSE](LICENSE)). Its built app includes the sherpa-onnx native runtime, which contains eSpeak NG (GPL-3.0-or-later), so the distributed app as a whole is covered by the [GPL-3.0](https://www.gnu.org/licenses/gpl-3.0.html). The complete source is this repository. It builds on, downloads or uses the following.

## Code

- **pfh59/eve-mcp-server** — MIT, Copyright (c) 2026 pfh59. The original public ESI MCP tool layer this project started from.
- **ModelContextProtocol C# SDK**, **Microsoft.Data.Sqlite**, **Microsoft.Extensions.\***, **System.Speech**, **System.Security.Cryptography.ProtectedData** — MIT, Microsoft / .NET Foundation.

## Data downloaded at runtime

- **EVE Online static data export (SDE), ESI and SSO** — CCP hf. Used under CCP's developer terms; not redistributed with this software.
- **Public contract snapshots** — [EVE Ref](https://docs.everef.net/datasets/public-contracts).
- **Wormhole statics table** (`system_static.csv`) — from [Pathfinder](https://github.com/exodus4d/pathfinder), MIT, Copyright (c) 2017 Mark Friedrich. Its license is saved next to the file (`PATHFINDER-LICENSE.txt`).
- **Wormhole systems, wormhole types, effects and signature sites** — from [WormholeSystems](https://github.com/wormholesystems/wormholesystems), MIT, Copyright (c) 2026 WormholeSystems. Its license is saved next to the files (`WORMHOLESYSTEMS-LICENSE.txt`).
- **Killmails and pilot statistics** — [zKillboard](https://zkillboard.com).
- **Live killmails** — [killmail.stream](https://killmail.stream/) and [EVE-KILL](https://api.eve-kill.com/api/feed).
- **Gate camp cross-check** — [EVE-CYNO DATA](https://data.eve-cyno.dev/docs/tools/get_gate_camps). Camp displays include the upstream source and licence information from the API under the [EVE-CYNO terms](https://data.eve-cyno.dev/terms).
- **Pilot behaviour profiles** (cyno deaths, bait, awoxing) — [EVE-KILL](https://eve-kill.com), open source.
- **Price history and live prices** — [Mokaam](https://www.mokaam.dk) and [EVE Tycoon](https://evetycoon.com).
- **Monthly kill baseline** — CCP's Monthly Economic Report data (kill dump), downloaded monthly and reduced to per-system hourly counts.
- **Thera / Turnur connections** — [EVE-Scout](https://www.eve-scout.com).
- **Market aggregates** — [Fuzzwork](https://market.fuzzwork.co.uk).
- **Wiki text** — [EVE University wiki](https://wiki.eveuniversity.org), CC BY-SA 4.0.
- **Kokoro v1.0** — [hexgrad/Kokoro-82M](https://huggingface.co/hexgrad/Kokoro-82M), Apache-2.0. The int8 export is downloaded from sherpa-onnx for optional neural speech.

## Libraries

- **SQLitePCLRaw** — Apache-2.0, SourceGear (SQLite bindings).
- **SQLite** — public domain (wallet history database).
- **QRCoder** — MIT, Raffael Herrmann and contributors (pairing QR code).
- **HtmlAgilityPack** — MIT, ZZZ Projects and contributors (patch notes and wiki page parsing).
- **ASP.NET Core (Kestrel)** — MIT, .NET Foundation (paired phone dashboard).
- **[sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx)** — Apache-2.0, k2-fsa and contributors (offline speech synthesis). Its native binaries use **[eSpeak NG](https://github.com/espeak-ng/espeak-ng)** (GPL-3.0-or-later) for phonemization.
- **[ONNX Runtime](https://github.com/microsoft/onnxruntime)** — MIT, Microsoft (neural inference). Apple Silicon builds use the Microsoft 1.32.0 native library. Other builds use the library included with sherpa-onnx.
- **[SharpZipLib](https://github.com/icsharpcode/SharpZipLib)** — MIT, SharpZipLib contributors (BZip2 decompression).

## Optional push

- Away push sends selected alerts to the pilot's configured **ntfy** topic.

## Test references (not distributed)

- **Pyfa** (GPL-3.0) and **refine** (AGPL-3.0, DarkFenX) — used only by the scripts in `optional/crosscheck/` to cross-check the fitting engine's numbers. Neither is included in or linked into EVE Board Computer; `optional/crosscheck/refine/refcheck` is a separate AGPL-3.0 test program.

## Bundled historical fit data

- **Historical item names and subsystem mappings** (`fit-aliases.json`, `fit-subsystems-2017.json`) — derived from CCP hf's historical EVE Online static data under [CCP's Developer License Agreement](https://developers.eveonline.com/license-agreement). The sources include [EVE Ref's CCP archive](https://docs.everef.net/datasets/), [Fuzzwork's historical conversions](https://www.fuzzwork.co.uk/dump/old/), and [Pyfa's historical data exports](https://sourceforge.net/projects/pyfa/files/db/). Exact inputs are listed in the [fit data source manifest](https://github.com/beepometer/eve-board-computer/blob/main/tools/fit-alias-sources.json).

## Bundled room data

- **Abyssal encounters** (`src/EveBoardComputer/Services/Abyss/rooms.json`) — adapted from [EVE University Wiki contributors, revision 232812](https://wiki.eveuniversity.org/index.php?title=Possible_rooms_in_Abyssal_Deadspace&oldid=232812), [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). Attribution, supplemental revisions and changes ship in `ABYSS-ROOMS-LICENSE.txt`. Weather-roll ranges come from [Abyssal filaments, revision 180510](https://wiki.eveuniversity.org/index.php?title=Abyssal_filaments&oldid=180510).

## Abyss evidence read at lookup

- **[Abyssal.Space](https://abyssal.space/)** by **ShiVAs** — public Abyssal run telemetry. The app caches normalized NPC observations and capture dates locally. EVE game data is subject to [CCP's Developer License Agreement](https://developers.eveonline.com/license-agreement). The [Abyssal Blackbox recorder](https://github.com/shivas/abyss-blackbox) is MIT-licensed.
- **[QSNA Abyssal Quick Reference](https://www.qsna.eu/eve/abyss)** — cross-check for Elite Lucifer Dramiel in T0, derived from Abyssal.Space telemetry.
- **CCP / zKillboard and EVE-KILL** — NPC participation in reported in-pocket losses, from the existing killfeed.
