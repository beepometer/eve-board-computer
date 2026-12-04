# Desktop OS integrations

Use `--desktop` for the Avalonia board. A packaged macOS board also opens from Finder or a login item. On Windows the default executable still opens the WinForms tray.

| Integration and boundary | Windows | macOS | Linux |
|---|---|---|---|
| Alerts · `IDesktopAlerts` | Notification-area balloon for an urgent event. Clicking it opens the event. A borderless, nonactivating popup shows reroutes. | A signed board bundle uses Notification Center. Allow notifications to see the alert and its Open or Stop action. An unbundled launch or denied permission uses a banner inside the board. | The session bus carries the alert to `org.freedesktop.Notifications`. The board listens for ActionInvoked and NotificationClosed. Missing service, failed delivery or missing action support uses the board banner. |
| Tray · Avalonia `TrayIcon` and `NativeMenu` | Notification area | Menu bar | Status notifier area on desktops with a tray host |
| Clipboard · `IClipboardWatch` | Scans has **Watch EVE clipboard**. The listener checks the clipboard owner's process, foreground PID, exact followed-pilot window title, online pilot and system. The clipboard sequence must match before and after the read. Explicit analysis also rejects a known copy from a different pilot. | **Analyze clipboard** reads on request. | **Analyze clipboard** reads on request. |
| Voice commands · `IVoiceCommands` | Settings → Alerts shows the configured shortcut. Enabling it registers the board's message-only window and uses the existing offline English recognizer. A hotkey conflict reports that the shortcut is in use. | The command setting is hidden. An enabled config key writes a warning to app.log. | Same as macOS. |
| Startup · `IAutostart` | Settings → Diagnostics writes the user's Run entry for the selected board mode. | On macOS 13 and later a signed board bundle registers its main app with SMAppService. An unbundled board writes a RunAtLoad plist in ~/Library/LaunchAgents. On earlier macOS versions the bundled login-item control is hidden. | **Start at login** writes an application entry under the XDG config directory's autostart folder. |
| Speech · `ISpeechOutput`, `VoiceOutput`, `SpeechPlayers` | Kokoro PCM playback and Windows system speech. | George and Nicole use Kokoro and afplay. System uses say. | PCM uses the first installed executable among pw-play, paplay and aplay. System requires espeak-ng or espeak. Only playable choices appear. With neither output the speech controls are hidden. |
| Away detection · `IInputIdle` | GetLastInputInfo | IOHIDSystem idle time | X11 screensaver idle time on X11, or the current logind session's IdleHint via loginctl. Without either signal, away delivery stays off and the away-push settings are hidden. |
| Logs · `ILogDiscovery` | The user's Documents/EVE/logs | ~/Documents/EVE/logs | Wine prefix overrides, Steam app 8500 in configured Steam libraries, Flatpak or Snap Steam, common Lutris/Heroic prefixes, Bottles and ~/Documents/EVE/logs. |
| Instance and shutdown · `DesktopInstance.Run`, desktop lifetime | Existing shared WinForms/Avalonia show event and mutex | Current-user pipe and mutex | Current-user pipe and mutex |

The menu offers Open, Analyze clipboard, Fights, Mute 30 min or Resume alerts, Pair phone and Quit. Mute changes the icon until alerts resume or the timer expires. Closing the board hides it. Launching it again reveals the existing window. Quit shuts down the UI and its in-process engine.

Reroute Stop targets the pilot and route ID that produced the notification. A failed save leaves Stop available to retry. A replaced route shows “Stop unavailable”. Banners stay inside the existing board and expire with the alert. A hidden board stays hidden. Where a native service is available, desktop notification settings and Focus or Do Not Disturb determine presentation. The app raises its window only for an explicit Open action. [Apple User Notifications](https://developer.apple.com/documentation/usernotifications/unusernotificationcenter) · [Freedesktop notification protocol](https://specifications.freedesktop.org/notification/latest/protocol.html)

Set `EveLogs__Path` to the logs directory containing Gamelogs or Chatlogs to override discovery on any OS. Diagnostics shows the missing folder and override even before sign-in. Hover over the missing-folder status for the resolved path.

## Packaging on macOS

Publish for the target architecture on a Mac with the .NET SDK and Xcode Command Line Tools. For example, from the repository root:

```sh
dotnet publish src/EveBoardComputer/EveBoardComputer.csproj -c Release -r osx-arm64 --self-contained true -o /tmp/eve-board-publish
bash packaging/macos-board.sh /tmp/eve-board-publish "$HOME/Applications/EVE Board Computer.app"
```

Use a new destination path. The script gives the app the bundle identifier `com.beepometer.eve-board-computer`, seals its managed resources, signs the bundle ad hoc and checks the signature. Login items launch this app without additional arguments. The LaunchAgent and XDG entries retain the apphost path or the dotnet host plus assembly path and pass `--desktop`. [Apple Service Management](https://developer.apple.com/documentation/servicemanagement/smappservice)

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

## Verification

| Platform | Passing tests | Rendered cases | Additional checks |
|---|---:|---|---|
| Windows | 1,959 | 155 Avalonia and 145 WinForms | The stock executable closed to the tray, reopened on a second launch and exited through Quit. With a sample route, the real popup preserved the foreground window and clicking Stop persisted the route change. |
| macOS | 1,845 | 155 Avalonia | The self-contained arm64 bundle passed strict signature verification and rendered headlessly. Kokoro generated 41,347 samples for George and 38,804 for Nicole. |
| Linux container | 1,845 | 155 Avalonia | A private D-Bus notification service delivered Stop with the expected pilot and route ID. Disabling action support exercised the banner fallback. |

The Windows clipboard listener rejected a wrong-pilot copy and a background copy. Explicit analysis accepted the followed pilot's fixture. A Windows Security dialog held foreground focus during the live test. A successful automatic foreground copy has replay coverage and still needs a live check.

On the headless Mac, afplay reported AudioQueueStart failure and say produced an AIFF with zero audio frames. Audible playback of all three voices remains an owner check.

## Owner checks on macOS

1. From Finder, launch the signed .app in Applications. Allow notifications, foreground EVE and trigger a reroute on a test route. Expand the notification, choose Stop and check that the same route remains stopped after restart. Repeat with notifications denied and inspect the board banner.
2. Start the unbundled app with `--desktop`. Check the reroute banner and Stop while the board is visible. Hide the board and confirm that receiving an alert leaves EVE focused.
3. Use each menu-bar item. Check the muted icon, resume, close to the menu bar, reopen by launching again, then Quit and confirm the engine exits.
4. Enable **Start at login** from the bundle. Approve the login item in System Settings if prompted, log out and back in, then disable it. Repeat from the unbundled app for its LaunchAgent. Test the two modes separately.
5. Play a sample with George, Nicole and System on the intended sound device. Copy a scan and use **Analyze clipboard**. Check an away alert after five minutes idle and Diagnostics with a missing and then valid log path.
