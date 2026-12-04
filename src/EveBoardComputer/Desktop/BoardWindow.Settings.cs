using Avalonia.Controls;

namespace EveBoardComputer.Desktop;

internal sealed partial class BoardWindow
{
    private string? _settingsSection;

    private string SettingsSection(string destination) => destination switch
    {
        "Pair phone" => "Phone",
        "Settings" => _settingsSection ?? SettingsPage.SampleSection(_data.Sample),
        _ => destination
    };

    private Control OpenSettings(string section, CancellationToken token)
    {
        _settingsSection = section;
        var context = new SettingsContext(_data, this, Run, FlightFeedback, Navigate, token);
        Control content;
        switch (section)
        {
            case "Phone":
                _phone = new PhonePage(_data, this, Run, token, () => Navigate("Diagnostics"));
                content = _phone.View;
                _refresh = _phone.Refresh;
                break;
            case "Alerts":
                var alerts = new AlertsPage(context);
                content = alerts.View;
                _refresh = alerts.Refresh;
                break;
            case "Intel channels":
                var intel = new IntelChannelsPage(context);
                content = intel.View;
                _refresh = intel.Refresh;
                break;
            case "Assistant":
                var assistant = new AssistantPage(context);
                content = assistant.View;
                _refresh = assistant.Refresh;
                break;
            case "Diagnostics":
                var diagnostics = new DiagnosticsPage(context);
                content = diagnostics.View;
                _refresh = diagnostics.Refresh;
                break;
            default:
                var characters = new CharactersPage(context, RefreshRail);
                content = characters.View;
                _refresh = characters.Refresh;
                break;
        }
        return SettingsPage.Frame(context, section, content);
    }
}
