using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using EveBoardComputer.Computer;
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
            _window = new BoardWindow(host.Services);
            lifetime.MainWindow = _window;
            using var stream = AssetLoader.Open(new Uri("avares://eve-board-computer/Assets/app-256.png"));
            var icon = new WindowIcon(stream);
            _window.Icon = icon;
            var menu = new NativeMenu();
            Add("Open", () => Reveal());
            Add("Analyze clipboard", () => { Reveal(); _window.AnalyzeClipboard(); });
            Add("Fights", () => Reveal("Fights"));
            var mute = Add("Mute 30 min", () =>
            {
                if (computer.AlertsMutedUntil is null) computer.MuteAlertsFor(TimeSpan.FromMinutes(30));
                else computer.ResumeAlerts();
            });
            menu.NeedsUpdate += (_, _) => mute.Header = computer.AlertsMutedUntil is null ? "Mute 30 min" : "Resume alerts";
            Add("Pair phone", () => Reveal("Pair phone"));
            Add("Quit", () => lifetime.Shutdown());
            var tray = new TrayIcon { Icon = icon, ToolTipText = "EVE Board Computer", Menu = menu, IsVisible = true };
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
            var registration = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping
                .Register(() => Dispatcher.UIThread.Post(() => lifetime.Shutdown()));
            var notifications = new DesktopNotifications(computer, host.Services.GetRequiredService<ILogger<DesktopNotifications>>(),
                alert => { Reveal(); _window.OpenEvent(alert); });
            lifetime.Exit += (_, _) => { registration.Dispose(); notifications.Dispose(); tray.Dispose(); _window.Stop(); };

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
