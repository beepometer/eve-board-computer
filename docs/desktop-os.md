# Desktop OS port checklist

Use the release packaging and smoke workflow for packaged builds. User instructions live in the [macOS](mac.md), [Linux](linux.md) and [configuration](configuration.md) guides.

- [x] Run the packaged arm64 render and MCP smoke checks, including strict bundle and native bridge signatures.
- [x] Run the Windows suite and the supported macOS suite with real SDE and wormhole fixtures.
- [ ] On Windows, verify Stop, the tray menu, and a successful foreground clipboard copy from the followed pilot. The earlier live run covered wrong-pilot and background rejection. Replay covers stable-sequence reads.
- [ ] On Linux, verify notification actions and the in-board fallback with a service that lacks actions.

## Behaviour coverage

| WinForms test or behaviour | Avalonia coverage |
|---|---|
| MainWindowTests.AutomaticClipboardAnalysisRejectsAReplacementAfterValidation | OperatingSystemTests.AutomaticClipboardAnalysisRejectsAReplacementAfterValidation exercises the live listener's policy with the replay engine and actual scan storage. |
| ClipboardIntelTests.AutomaticAnalysis_RequiresTheFollowedPilotWindowTitle and AutomaticAnalysis_RequiresTheValidatedSequenceAcrossRead | OperatingSystemTests.AutomaticCopyRequiresFollowedPilotAndForegroundOwner and AutomaticCopyRejectsReplacementBeforeOrDuringRead cover title, foreground PID, sequence changes and denied reads. |
| ClipboardIntelTests.LocalMemberList_IsRecognised, DScan_IsRecognised, ProbeScanner_IsRecognised, EftFit_IsIgnored and OtherText_IsIgnored | FlightBoardTests.ExplicitClipboardAnalysisRecognizesOnlyEveCopies |
| ClipboardIntelTests.HullCountsShowFiveHullTypesAndTheRemainingIdentifiedShips | FlightBoardTests.ClipboardHullCountsShowFiveTypesAndTheRemainingShips |
| MainWindowTests.RerouteNotificationKeepsStopAvailableAfterSaveFailure | OperatingSystemTests.NotificationStopRetainsThePilotAndRouteOnSaveFailure and MissingOrDeniedNotificationsKeepStopInBanner |
| MainWindowTests.AFailedSpeechVoiceSaveRestoresTheLastSuccessfulSelection | SettingsPageTests.AFailedSpeechVoiceSaveRestoresTheLastSuccessfulSelection |
| VoiceCommandsTests.Phrases_MapToCommands, Hotkeys_Parse, BadHotkeys_AreRejected, MissingMicrophoneDisposesTheRecognizerAndReportsAudioUnavailable and DangerReportsOnlyCoveredActivityAndAvailableBaseline | The Windows board uses the same VoiceCommands implementation covered by these five tests. They run on Windows. OperatingSystemTests.VoiceCommandSettingBindsOnlyWhenAnAdapterExists and SettingsPageTests.VoiceCommandsShowTheConfiguredWindowsHotkey run on all platforms. |
| Second launch and tray state | DesktopBoardTests.SecondLaunchSignalsTheOwnerAndDoesNotStartAnotherEngine and OperatingSystemTests.TrayCommandsFollowMuteState |

OperatingSystemTests also covers literal startup arguments, failed writes, startup removal, a secondary Steam library, Wine prefixes, the log override and missing speech or idle adapters. SettingsPageTests.MissingLogsShowTheOverrideWithNoSignedInPilot exercises the Diagnostics row.

## Owner checks on macOS

1. Open the signed app from Applications, allow notifications, and confirm a reroute leaves EVE focused and Stop persists after restart.
2. Deny notifications, then run the unbundled board and check the in-board Stop banner in both cases.
3. Try each menu-bar action and check the mute icon, close-to-tray, second-launch reveal and Quit.
4. Test Start at login across logout and login with the bundled login item and the unbundled LaunchAgent, one at a time.
5. Play George, Nicole and System on your audio device, analyze a copied scan, and check away alerts and log discovery.
