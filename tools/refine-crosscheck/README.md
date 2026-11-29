# Cross-checking the fitting engine against refine

[refine](https://github.com/DarkFenX/refine) is DarkFenX's Rust fitting engine (the author of
Pyfa's engine), a second reference independent of Pyfa. It covers what the Pyfa check did not:
overheating, system effects (wormhole classes), boosters and Reactive Armor Hardener adaptation.

refine is AGPL-3.0 and is **not** part of this repository. `refcheck/` is a small separate
program that links it, so it is AGPL-3.0 too; nothing from it goes into EVE Board Computer.

```
git clone https://github.com/DarkFenX/refine.git refine      # checked at commit b46c01f
rustup toolchain install nightly                               # refine needs nightly features
# extract CCP's SDE JSONL zip into a folder, e.g. sde\
cargo build --release --manifest-path refcheck\Cargo.toml
python eft_to_refine.py path\to\sde.zip fits-extra.json refine_in.json
refcheck\target\release\refcheck.exe sde refine_in.json > refine_out.json
python compare3.py path\to\eve-board-computer.exe fits-extra.json - refine_out.json
```

For the three-way check with Pyfa, pass the Pyfa output (see `../pyfa-crosscheck`) instead of `-`
and the 20 Pyfa fits. `fits-extra.json` entries take optional `overheat`, `environment` (our
wording) with `env_type` (the SDE name), `boosters` and `enemy` (`em,th,kin,exp` weights).

Result on 2026-11-29 (SDE build 3754864, all skills V):
- The 20 Pyfa fits: ours never disagreed with both. Where refine differs, ours and Pyfa agree:
  refine gives align time as the whole-second warp tick (ours gives that as `warps_in_s`) and
  capacitor stability as an average level.
- 9 more fits for overheating, Wolf-Rayet C4 / Pulsar C2 / Magnetar C3, two boosters and a
  Reactive Armor Hardener against two damage profiles: all within tolerance after two fixes it
  found (resists may not go below 0%; the hardener pre-multiplies armor resonances).
