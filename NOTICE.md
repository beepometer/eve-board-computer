# Third-party notices

EVE Board Computer is MIT-licensed (see [LICENSE](LICENSE)). It builds on, downloads or uses the following.

## Code

- **pfh59/eve-mcp-server** — MIT, Copyright (c) 2026 pfh59. The original public ESI MCP tool layer this project started from.
- **ModelContextProtocol C# SDK**, **Microsoft.Extensions.\***, **System.Speech**, **System.Security.Cryptography.ProtectedData** — MIT, Microsoft / .NET Foundation.

## Data downloaded at runtime

- **EVE Online static data export (SDE), ESI and SSO** — CCP hf. Used under CCP's developer terms; not redistributed with this software.
- **Wormhole statics table** (`system_static.csv`) — from [Pathfinder](https://github.com/exodus4d/pathfinder), MIT, Copyright (c) 2017 Mark Friedrich. Its license is saved next to the file (`PATHFINDER-LICENSE.txt`).
- **Wormhole systems, wormhole types, effects and signature sites** — from [WormholeSystems](https://github.com/wormholesystems/wormholesystems), MIT, Copyright (c) 2026 WormholeSystems. Its license is saved next to the files (`WORMHOLESYSTEMS-LICENSE.txt`).
- **Killmails and pilot statistics** — [zKillboard](https://zkillboard.com).
- **Pilot behaviour profiles** (cyno deaths, bait, awoxing) — [EVE-KILL](https://eve-kill.com), open source.
- **Price history and live prices** — [Mokaam](https://www.mokaam.dk) and [EVE Tycoon](https://evetycoon.com).
- **Monthly kill baseline** — CCP's Monthly Economic Report data (kill dump), downloaded monthly and reduced to per-system hourly counts.
- **Thera / Turnur connections** — [EVE-Scout](https://www.eve-scout.com).
- **Market aggregates** — [Fuzzwork](https://market.fuzzwork.co.uk).
- **Wiki text** — [EVE University wiki](https://wiki.eveuniversity.org), CC BY-SA 4.0.

## Libraries

- **QRCoder** — MIT, Raffael Herrmann and contributors (pairing QR code).
- **ASP.NET Core (Kestrel)** — MIT, .NET Foundation (web control center).
- **NAudio.Wasapi** — MIT, Mark Heath and contributors (per-app volume for ducking EVE's sound).

## Optional services the pilot configures

- Phone push through the pilot's own **ntfy** topic or **Discord** webhook; **Philips Hue** lights through the local bridge API. Nothing is sent unless the pilot enters these.

## Optional audio download

Piper is an optional manual installation. When configured, the app can refresh a locally installed model against the pinned voice revision.

- **Piper** text-to-speech engine — [rhasspy/piper](https://github.com/rhasspy/piper), MIT, including espeak-ng data (GPL-3.0, used as a separate program).
- **Voice models** (`en_GB-jenny_dioco-medium`, `en_GB-alan-medium`, `en_US-amy-medium`, `en_US-lessac-medium`) — from [rhasspy/piper-voices](https://huggingface.co/rhasspy/piper-voices); each voice has its own dataset license, listed in its model card there. Downloaded from a pinned commit of that repository (the v1.0.0 release files) and verified against pinned SHA-256 hashes.

## Trademarks

EVE Online and the EVE logo are the registered trademarks of CCP hf. This is a fan-made tool, not affiliated with or endorsed by CCP hf.

## Test references (not distributed)

- **Pyfa** (GPL-3.0) and **refine** (AGPL-3.0, DarkFenX) — used only by the scripts in `optional/crosscheck/` to cross-check the fitting engine's numbers. Neither is included in or linked into EVE Board Computer; `optional/crosscheck/refine/refcheck` is a separate AGPL-3.0 test program.
