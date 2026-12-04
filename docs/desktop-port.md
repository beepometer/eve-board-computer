# Desktop port contract

Temporary reference for slices 1–7. The reference is main at `09e28ae`. In an empty `EVEBC_DATA`, `--tray --render-ui DIR` produces 138 window images and six menu/notification images. `--tray --render-web DIR` adds 32 phone images. The Mac reference directory is `../_baseline/winforms/`. Slice 2 renders 53 of these window states, including the two Orders selections reached from Timers. The inspected pairs are in `../_baseline/comparisons/`.

## Building a page

- Use opt-in `--desktop`. Both TFMs compile `Desktop/`. The desktop owns the in-process engine with host role `tray`, including yield from an on-demand engine. Windows shares the WinForms show event and mutex. A second Unix launch signals the first over a current-user pipe. Explicit MCP and redirected-stdin MCP keep their existing entry points. An interactive Unix terminal can be an SSH session, so the no-flag entry still starts the headless engine.
- Write a code-first page in its own file. Register its destination in `BoardWindow.Navigate`. Use `BoardData` for the followed pilot, engine clock and cached observations. Project evidence into C# records before constructing controls. Tests can call these projections without initializing Avalonia. Keep an absent observation nullable. Bind commands to pilot and object IDs. Pass the page cancellation token to asynchronous work and discard late completions after navigation or a pilot change.
- Use `BoardControls` for Page, Heading, Column, Card, Section, Caption, Row, Field, Action, Toggle, Input, Picker and Badge. Geometry uses 96-DPI logical units. The rail is 132, the content column 680, the horizontal inset 18 and the scroll gutter 20. The default client area is 888 × 608, minimum 868 × 512. Colours come from `Tray/Theme.cs`. Inter substitutes for Segoe UI across all render platforms. Use labels and controls for interaction and reserve feedback text for actual state.
- Keep read-only tables selectable by keyboard. Orders uses the core MIT ListBox, a six-column row template, and a footer driven by the selected (pilot ID, order ID). The list provides selection, focus and virtualization in the core release. Its template controls wrapping and the whole-row viewport without another package. The separate [Avalonia DataGrid](https://github.com/AvaloniaUI/Avalonia.Controls.DataGrid) receives maintenance fixes. Measure wrapped rows and reserve complete row slots at every window height. Use numeric engine values for sorting. Keep selection and scrolling across refreshes. A haul route handed to Route must retain its quote, tax pilot, item, quantity, origin and destination.
- Read sample data through `BoardSample`, `TradingSample` and the embedded WebUi demo. Pass the clock explicitly. Live and headless modes use the same pages. Add a named case to `DesktopRender.Cases` and a projection or interaction assertion in `tests/EveBoardComputer.Tests/Desktop/`. Run `--render-desktop DIR` in a fresh data root. Linux headless Skia requires libfontconfig1. Skia renders the window at scale 1 with the embedded font and the phone fixture's UTC instant. Compare the regular viewport and any full-page or open-picker variants. The navigation switch and render manifest are shared integration points.
- Scans, Timers, most Settings sections, other Trading views and the lot-basis editor, clipboard analysis and other OS integrations belong to later slices. Clipboard provenance and the user's explicit trading or routing confirmations belong in the adapters and commands that perform those operations.

Call `BoardWindow.OpenRoute(origin, destination, options)` to hand a trip to Route. A null origin uses the followed pilot’s current system. `RouteOptions` controls whether the planner opens and checks immediately. Its optional `HaulTrip` retains the quote, tax pilot, both hubs and any saved plan. Checking can show a public preview. For a haul, watch actions require following the tax pilot. Route asks for confirmation before replacing waypoints. Returning to Haul restores the shortlist and selection when the tax pilot still matches.

## WinForms cases

Names below omit `window-` and `.png` unless a different prefix is given. A full-content capture that exceeds the viewport appends `-full`. Braces enumerate suffixes. `CapturePicker` opens the named control. The executable order, prior state and resizing are in `TrayApp.RenderUi`.

| Page | Case names | Builder or state |
|---|---|---|
| Ship | ship, ship-maximized | `ShowConnectedDemo()`, normal then maximized |
| Ship | first-run, first-run-maximized, first-run-retry, first-run-ready | `ShowFirstRunDemo(false)`, then `failed: true` or `ready: true` |
| Ship | ship-{docked-confessor,undock-no-charges,single-order,quiet} | `ShowConnectedDemo` with quiet+docked, undockCharge, quiet+singleOrder, quiet respectively |
| Ship | ship-muted, ship-assistant, ship-trigger | Quiet + `MuteAlertsFor(30 min)` and refresh, quiet + saved assistant, `ShowPrepDemo("flight")` |
| Ship | ship-reroute-{auto,stopped,security,evidence} | `ShowRerouteDemo(suffix)` |
| Ship | ship-multibox, ship-pilot-picker-open | `ShowMultiboxDemo()`, second opens Followed pilot |
| Route | route, route-{shortest,public,checking,detour,confirm-detour,confirm,confirm-low-sec,watching,unavailable,off-route} | `ShowRouteDemo()` or suffix as state, with `off_route` for off-route |
| Route | route-assistant, route-assistant-watch-{proposed,armed,paused} | `ShowRouteDemo("watching", setBy: "Codex")` or `assistantWatch: suffix` |
| Route | route-confirm-auto-reroute-off, route-reroute-{auto,stopped,security,evidence}, route-multibox | Freeze AutoReroute false then confirm, or `ShowPage("Route")` after the corresponding Ship demo |
| Route | route-mission-{variants,preview,tracked}, route-mission-picker-open, route-mission-level-open | `ShowPrepDemo(suffix)`; pickers use variants / Mission variant and filters / Mission level |
| Scans | scans, scans-share, scans-ask, scans-question | `ShowPrepDemo("scans")`; open D-scan Share; connected assistant + `ShowPage("Scans")`; `CreateScanPreviewDemo()` dialog |
| Fights | fights, fights-viewport, fights-share, fights-ask, fights-debrief | `OpenFights()`, full and viewport; click Share; reopen with connected or saved assistant |
| Fights | fights-partial, fights-killmail, fights-scroll | `ShowPartialReviewDemo()`, `ShowLossDemo()`, `ShowFightScrollDemo()` (viewport) |
| Trading | trading-ship-orders, timers-order, timers-order-alt | Open ship-board-orders after quiet, or `ShowTimers()` and open inbox-order-1-1 / inbox-order-2-6 |
| Trading | trading-{orders,buy,unchecked,ownership,missing-basis,all,alt,empty,signed-out} | `ShowTradingDemo` states review, buy, unchecked, ownership, basis, all, alt, empty, signed-out respectively |
| Trading | trading-orders-ask, trading-buy-ask, trading-add-basis | Connected assistant + review / buy. In basis click order-lot-basis |
| Trading | trading-orders-minimum, trading-orders-wide, trading-pilot-picker-open | `ShowTradingDemo("all")` at 868 × 512, 1044 × 708, or open Trading character |
| Trading | trading-{performance,partial,missing-journal,closed}, trading-performance-scroll, trading-sale-basis | `ShowTradingDemo` states performance, partial, journal, closed; scroll at minimum size; open performance-lot-basis in partial |
| Trading | trading-{hubs,haul,contracts}, trading-contract-match | `ShowOpportunityDemo(suffix)` or `ShowOpportunityMatchDemo()` |
| Trading / Route | trading-haul-{route,route-shortest,watch,off-route} | Haul → opportunity-action → route-shortest → route-safer + haul-watch → `DeviateHaulWatchDemo()` |
| Trading / Route | trading-haul-{plan,saved-only,below-floor,plan-route} | Saved assistant + haul; repeat with `withoutQuotes: true`; BelowFloor + haul; click haul-plan-route |
| Trading | trading-haul-{origin,destination}-open, trading-contract-region-open | `ShowOpportunityDemo("haul")` + Origin / Destination, or contracts + Pickup region |
| Timers | timers, timers-checks-off, timers-board-paused, timers-history, timers-event | `ShowTimers()` with defaults, Watchers false, Enabled false; `history: true`; `OpenEvent(Recent(1)[0])` |
| Timers | timers-inbox, timers-contract, timers-contract-partial, timers-contract-expired | `ShowTimers(fullDemo: true)`; open inbox-contract-1-710001 / inbox-contract-2-710002; `ShowContractDemo(expired: true)` |
| Settings | settings-{characters,phone,alerts,assistant,diagnostics}, settings-modules, settings-diagnostics-wide | `ShowSetting(section)`; `ShowModulesDemo()`; Diagnostics in wide window |
| Settings | settings-characters-signed-out, settings-diagnostics-{downloading,retry,ready} | Characters after first-run / signed-out. Diagnostics after each `ShowFirstRunDemo` state |
| Settings | settings-intel-channels-{test,cooldown,expired}, settings-assistant-prompt | Freeze TMA → Tama; `ShowIntelTestDemo(false)`, cooldown true, expired true. `ShowAssistantPromptDemo()` |
| Settings | settings-phone-pairing, settings-phone-https-{certificatesoff,available,portinuse,unavailable}, settings-phone-lan, settings-phone-paired, settings-phone-unavailable | `ShowPairingDemo(false)`, repeat with Serve state; `ShowPairingNetworkDemo()`; `ShowPairingDemo(true)` then unavailable true |
| Settings | settings-alerts-{no-phones,paired,setup,enabled,ntfy,muted} | `ShowPhoneAlertsSetupDemo(false, false)`, (false), (); freeze Voice + PushUrl + Deadlines/Gate and repeat (false), (false, false); mute 30 min and show Alerts |
| Settings | settings-voice, settings-voice-open, settings-contract-source-open, settings-prompt-picker-open | Resume alerts, freeze Voice true, show Alerts; open Voice, Characters / Contract source, Assistant / Prompt |
| Tray | tray-menu, tray-muted, tray-reroute-{auto,stopped,security,evidence} | `BuildMenu(muted: false/true)` or `RerouteNotification(DemoReroute(state))` |
| Phone web | web-{docked,position-unknown,flight,muted,undock-no-charges,reroute,reroute-tackle,camp,reported,tackle,tackle-gate-kill,alt-tackle,alt-reroute,alt-watch,pointed,scrambled-hull,hull,under-fire,cap,reroute-failed,reroute-restored,reroute-stopped,event,event-tackle,offline,push-off,push-on,push-blocked,push-retry,push-unavailable,push-install,pair} | `WebUiDemo.Shots` with the matching scenario, except flight uses default, reroute-failed uses failed, reroute-restored uses restored. 400 × 860 |

## Behavioural baseline

The plan predates this checkout. Main has **seven** files in `tests/EveBoardComputer.Tests/Tray/` with **63** fact/theory methods. The release assembly guard is a separate eighth reference.

| Test file | Behaviour |
|---|---|
| MainWindowTests | Navigation labels/counts; centered content, whole rows and focus; Ship warnings, named hull, setup and drill-downs; fight UTC precision; inbox coverage, contracts and signed-out actions; route recheck cancellation, detour confirmation and Stop retry; trading selection, haul quote and tax-pilot identity; logout cleanup, phone listener/device age, voice-save rollback, push setup and assistant labels |
| CharacterRosterTests | Last published snapshot stays readable under contention; changed grants appear after refresh |
| ClipboardIntelTests | Automatic parsing requires the followed pilot's window and a stable clipboard sequence; recognizes local, directional and probe scans, summarizes hull counts and ignores fittings/unrelated text |
| AssistantSetupTests | Codex shim preserves paths with shell characters; Claude registers the launcher in user scope |
| McpLauncherTests | PowerShell exchanges stdio JSON-RPC messages while stdin stays open |
| ProgressDialogTests | Cancelling/closing waits for download work to exit before dismissing the dialog |
| VoiceCommandsTests | Phrase mapping, hotkey parsing/rejection, recognizer disposal after microphone failure, coverage-aware spoken danger reports |
| ReleaseAssemblyTests (project root) | Checks the app, module API and Windows launcher metadata for prohibited capture and OCR references and imports |
