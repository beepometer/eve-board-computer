using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using EveBoardComputer.Computer;
using EveBoardComputer.Setup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Desktop;

internal sealed class BoardApplication(IHost host) : Application
{
    private BoardWindow? _window;
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
        Resources["SystemControlHighlightListAccentLowBrush"] = BoardControls.Selected;
        Resources["SystemControlHighlightListAccentMediumBrush"] = BoardControls.Selected;
        Resources["SystemControlHighlightListAccentHighBrush"] = BoardControls.Edge;
        Resources["SystemControlHighlightListLowBrush"] = BoardControls.Hover;
        Resources["ComboBoxDropDownBackground"] = BoardControls.Surface;
        Resources["ComboBoxDropDownBorderBrush"] = BoardControls.Edge;
        Resources["ComboBoxItemBackgroundSelected"] = BoardControls.Edge;
        Resources["ComboBoxItemBackgroundSelectedPointerOver"] = BoardControls.Hover;
        Resources["ComboBoxItemThemePadding"] = new Thickness(6, 1);
        Resources["ComboBoxDropdownBorderPadding"] = new Thickness(0);
        Resources["ButtonBackgroundDisabled"] = BoardControls.Surface;
        Resources["ButtonForegroundDisabled"] = BoardControls.Dim;
        Resources["ButtonBorderBrushDisabled"] = BoardControls.Edge;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            var computer = host.Services.GetRequiredService<BoardComputer>();
            var quitting = false;
            _window = new BoardWindow(host.Services, quit: Quit);
            lifetime.MainWindow = _window;
            var icon = BoardTray.LoadIcon(false);
            _window.Icon = icon;
            var menu = new NativeMenu();
            var mutedIcon = BoardTray.LoadIcon(true);
            var tray = new TrayIcon { Icon = icon, ToolTipText = "EVE Board Computer", Menu = menu, IsVisible = true };
            bool? muted = null;
            Action[] actions = [() => Reveal(), () => { Reveal(); _window.AnalyzeClipboard(); }, () => Reveal("Fights"),
                ToggleMute, () => Reveal("Pair phone"), Quit];
            var labels = BoardTray.Labels(false);
            for (var i = 0; i < actions.Length; i++) Add(labels[i], actions[i]);
            void RefreshMute()
            {
                bool next = computer.AlertsMutedUntil is not null;
                if (next == muted) return;
                muted = next;
                ((NativeMenuItem)menu.Items[3]).Header = BoardTray.Labels(next)[3];
                tray.Icon = next ? mutedIcon : icon;
            }
            void ToggleMute()
            {
                if (computer.AlertsMutedUntil is null) computer.MuteAlertsFor(TimeSpan.FromMinutes(30));
                else computer.ResumeAlerts();
                RefreshMute();
            }
            menu.NeedsUpdate += (_, _) => RefreshMute();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => RefreshMute();
            RefreshMute();
            timer.Start();
            tray.Clicked += (_, _) => Reveal();
            TrayIcon.SetIcons(this, [tray]);
            _window.Closing += (_, e) =>
            {
                if (!e.IsProgrammatic && e.CloseReason == WindowCloseReason.WindowClosing)
                {
                    e.Cancel = true;
                    _window.Hide();
                }
            };
            lifetime.ShutdownRequested += (_, e) =>
            {
                if (!_window.HasPendingRouteCommands) return;
                e.Cancel = true;
                Dispatcher.UIThread.Post(Quit);
            };
            var registration = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping
                .Register(() => Dispatcher.UIThread.Post(Quit));

            async void Quit()
            {
                if (quitting || _window is not { } window) return;
                quitting = true;
                await window.StopAsync();
                lifetime.Shutdown();
            }
            var log = host.Services.GetRequiredService<ILogger<DesktopNotifications>>();
            IDesktopAlerts? native;
            var voice = new DesktopVoice(host.Services.GetService<Func<IVoiceCommands>>(), log);
            bool exiting = false;
#if WINDOWS
            native = new WindowsDesktopAlert();
            var clipboard = host.Services.GetService<IClipboardWatch>() as IDisposable;
#else
            native = OperatingSystem.IsLinux() ? new LinuxDesktopAlerts() : MacBoard.Bundled ? new MacDesktopAlerts() : null;
#endif
            void SyncVoice()
            {
                if (!exiting) voice.Update(computer.Config.VoiceCommands);
            }
            void ConfigChanged() => Dispatcher.UIThread.Post(SyncVoice);
            computer.ConfigChanged += ConfigChanged;
            SyncVoice();
            var notifications = new DesktopNotifications(computer, log,
                alert => { Reveal(); _window.OpenEvent(alert); }, native, _window.ShowBanner);
            lifetime.Exit += (_, _) =>
            {
                exiting = true;
                computer.ConfigChanged -= ConfigChanged;
                voice.Dispose();
#if WINDOWS
                clipboard?.Dispose();
#endif
                timer.Stop();
                registration.Dispose();
                notifications.Dispose();
                tray.Dispose();
                _window.Stop();
            };

            NativeMenuItem Add(string title, Action action)
            {
                var item = new NativeMenuItem(title);
                item.Click += (_, _) => action();
                menu.Add(item);
                return item;
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    internal void Reveal(string? destination = null)
    {
        if (_window is null) return;
        if (destination is not null) _window.Navigate(destination);
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
}
