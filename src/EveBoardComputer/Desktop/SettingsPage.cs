using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using EveBoardComputer.Computer;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed record SettingsContext(BoardData Data, Window Owner, Action<Func<Task>> Run, Action<string?> Feedback,
    Action<string> Navigate, CancellationToken Stop)
{
    internal BoardComputer Computer => Data.Computer;
    internal const string Repository = "https://github.com/beepometer/eve-board-computer";

    internal bool Save(Action<ComputerConfig> change)
    {
        if (Stop.IsCancellationRequested) return false;
        try
        {
            Computer.Configure(change);
            return true;
        }
        catch (Exception ex) when (ex is EngineInactiveException or IOException or UnauthorizedAccessException)
        {
            Feedback(ex switch
            {
                EngineInactiveException => "Open the active instance",
                SettingsLoadException => ex.Message,
                _ => "Settings could not be saved"
            });
            return false;
        }
    }

    internal void Open(string target) => Run(async () =>
    {
        Stop.ThrowIfCancellationRequested();
        var opened = true;
        if (Path.IsPathFullyQualified(target))
        {
            try { using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch (Win32Exception) { opened = false; }
        }
        else opened = await Owner.Launcher.LaunchUriAsync(new Uri(target));
        if (!opened && !Stop.IsCancellationRequested) Feedback("Could not open");
    });

    internal void Copy(string content) => Run(async () =>
    {
        Stop.ThrowIfCancellationRequested();
        if (Owner.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(content);
        if (!Stop.IsCancellationRequested) Feedback("Copied");
    });
}

internal static class SettingsPage
{
    internal static readonly string[] Sections = ["Characters", "Phone", "Alerts", "Assistant", "Diagnostics"];

    internal static string SampleSection(string? sample) => sample switch
    {
        { } name when name.StartsWith("settings-phone", StringComparison.Ordinal) => "Phone",
        { } name when name.StartsWith("settings-intel-", StringComparison.Ordinal) => "Intel channels",
        { } name when name.StartsWith("settings-alerts", StringComparison.Ordinal) || name.StartsWith("settings-voice", StringComparison.Ordinal) => "Alerts",
        "settings-assistant" or "settings-assistant-prompt" or "settings-prompt-picker-open" => "Assistant",
        { } name when name.StartsWith("settings-diagnostics", StringComparison.Ordinal) => "Diagnostics",
        "settings-modules" => "Diagnostics",
        _ => "Characters"
    };

    internal static StackPanel Frame(SettingsContext context, string section, Control content)
    {
        var intel = section == "Intel channels";
        var tabs = Row(Sections.Select(name => Tab(name, context, intel ? "Alerts" : section)).ToArray());
        tabs.Margin = new Thickness(0, 4, 0, 16);
        var heading = (StackPanel)Heading("Settings", utc: intel);
        if (intel) heading.Spacing = 26;
        return Page(heading, tabs, content);
    }

    private static Control Tab(string name, SettingsContext context, string active)
    {
        var tab = BoardControls.Action(name, () => context.Navigate(name), name == active, 34);
        AutomationProperties.SetName(tab, name == active ? $"{name}, selected" : name);
        return tab;
    }
}

internal static class SettingsControls
{
    internal static Button Button(string text, Action? action, bool primary = false, int width = 0, int height = 34)
    {
        var button = BoardControls.Action(text, action, primary, height);
        if (width > 0) button.Width = width;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        return button;
    }

    internal static StackPanel Line(int height, params Control[] children)
    {
        var row = Row(children);
        row.MinHeight = height;
        return row;
    }

    internal static CheckBox Check(string label, bool active, Func<bool, bool> save)
    {
        CheckBox? check = null;
        check = Toggle(label, active, value =>
        {
            if (value == active) return;
            if (save(value)) active = value;
            else check!.IsChecked = active;
        });
        check.Padding = new Thickness(0);
        check.MinHeight = 0;
        check.CornerRadius = new CornerRadius(0);
        check.Resources["CheckBoxCheckBackgroundFillChecked"] = Cyan;
        check.Resources["CheckBoxCheckGlyphForegroundChecked"] = Back;
        check.Resources["CheckBoxCheckBackgroundStrokeUnchecked"] = Dim;
        check.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find("NormalRectangle") is not Border mark) return;
            mark.Width = mark.Height = 13;
            mark.HorizontalAlignment = HorizontalAlignment.Center;
            mark.BorderThickness = new Thickness(1);
        };
        return check;
    }

    internal static ComboBox SavedPicker(string label, string[] choices, Func<string> active, Func<string, bool> save, int width)
    {
        ComboBox? picker = null;
        picker = CenteredPicker(label, choices, active(), width, selected =>
        {
            var prior = active();
            if (selected != prior && !save(selected)) picker!.SelectedItem = prior;
        });
        return picker;
    }

    internal static ComboBox CenteredPicker(string label, string[] choices, string selected, int width, Action<string> change)
    {
        var picker = Picker(label, choices, selected, width, change);
        picker.VerticalAlignment = VerticalAlignment.Center;
        return picker;
    }

    internal static TextBox Box(string label, string? value, int width, int height = 25)
    {
        var input = Input(label, value);
        input.Width = width;
        input.Height = height;
        input.HorizontalAlignment = HorizontalAlignment.Left;
        input.VerticalAlignment = VerticalAlignment.Center;
        input.MinHeight = 0;
        input.Padding = new Thickness(5, 1);
        input.CornerRadius = new CornerRadius(0);
        input.TextWrapping = height > 30 ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap;
        input.AcceptsReturn = height > 30;
        return input;
    }

    internal static NumericUpDown Number(string label, int value, int min, int max, int width = 68, int step = 1)
    {
        var number = new NumericUpDown
        {
            Minimum = min, Maximum = max, Value = value, Increment = step, FormatString = "0",
            Width = width, Height = 22, MinHeight = 0, MinWidth = 0, Padding = new Thickness(4, 0, 0, 0),
            ShowButtonSpinner = false, Background = Surface, Foreground = Ink, BorderBrush = Dim, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(0)
        };
        number.InnerRightContent = Column(Arrow("▴", "Increase", step), Arrow("▾", "Decrease", -step));
        AutomationProperties.SetName(number, label);

        Button Arrow(string glyph, string name, int delta)
        {
            var button = Button(glyph, () => number.Value = Math.Clamp((number.Value ?? min) + delta, min, max),
                width: 16, height: 10);
            button.FontSize = 10;
            button.Padding = new Thickness(0);
            button.IsTabStop = false;
            button.Background = Edge;
            AutomationProperties.SetName(button, $"{name} {label}");
            return button;
        }
        return number;
    }

    internal static async Task<bool> ConfirmAsync(SettingsContext context, string title, string question, string verb)
    {
        var dialog = new Window
        {
            Title = title, Width = 422, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Back, FontFamily = Font, FontSize = Body, Foreground = Ink
        };
        var cancel = Button("Cancel", () => dialog.Close(false));
        cancel.IsCancel = true;
        dialog.Content = new Border
        {
            Padding = new Thickness(18),
            Child = Column(Caption(question, Ink), new Border
            {
                Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
                Child = Row(cancel, Button(verb, () => dialog.Close(true), primary: true))
            })
        };
        using var cancelOnNavigation = context.Stop.Register(() =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
        context.Stop.ThrowIfCancellationRequested();
        return await dialog.ShowDialog<bool>(context.Owner);
    }
}
