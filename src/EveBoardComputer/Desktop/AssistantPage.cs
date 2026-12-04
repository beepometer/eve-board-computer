using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using EveBoardComputer.Computer;
using EveBoardComputer.Tools;
using static EveBoardComputer.Desktop.BoardControls;
using static EveBoardComputer.Desktop.SettingsControls;

namespace EveBoardComputer.Desktop;

internal sealed record AssistantClientRow(string Name, string LastUsed, string? Action, string? Cli = null);
internal sealed record AssistantPromptField(string Label, bool Required, bool Multiline);
internal static class AssistantProjection
{
    internal static AssistantClientRow[] Rows(IReadOnlyList<AssistantClient> clients)
    {
        AssistantClientRow BuiltIn(string name, string action, string? cli = null)
            => new(name, LastUsed(clients.FirstOrDefault(c => c.Name == name)), action, cli);

        return [BuiltIn("Claude Code", "Set up", "claude"), BuiltIn("Claude Desktop", OperatingSystem.IsWindows() ? "Download .mcpb" : "Copy command"),
            BuiltIn("Codex", "Set up", "codex"),
            .. clients.Where(c => c.Name is not ("Claude Code" or "Claude Desktop" or "Codex"))
                .OrderBy(c => c.Name).Select(c => new AssistantClientRow(c.Name, LastUsed(c), null)),
            new("Other MCP client", "", "Copy command")];
    }

    internal static string LastUsed(AssistantClient? client)
        => client?.LastUsed is { } at ? EveTime.Stamp(at.UtcDateTime) : client is null ? "—" : "Awaiting first use";

    internal static AssistantPromptField[] Fields(AssistantPrompt prompt) => prompt.Method.GetParameters().Select(p =>
    {
        var name = p.Name!;
        return new AssistantPromptField(name == "eft" ? "EFT" : char.ToUpperInvariant(name[0]) + name[1..],
            !p.IsOptional, name is "eft" or "evidence" or "local");
    }).ToArray();

    internal static string? Prompt(AssistantPrompt prompt, IReadOnlyList<AssistantPromptField> fields, string?[] input)
    {
        var values = input.Select(value => string.IsNullOrWhiteSpace(value) ? null : value).ToArray();
        return fields.Where((field, i) => field.Required && values[i] is null).Any() ? null : prompt.Text(values);
    }
}

internal sealed class AssistantPage
{
    private readonly SettingsContext _context;
    private readonly AssistantActivity _activity;
    private readonly StackPanel _clients = Column();
    private readonly HashSet<string> _settingUp = [];
    private AssistantClientRow[]? _shown;

    internal Control View { get; }

    internal AssistantPage(SettingsContext context)
    {
        _context = context;
        _activity = context.Data.Get<AssistantActivity>();
        View = Column(Card(Line(34, Field("Client", 142), Field("Last used · UTC", 185)), _clients), Prompts());
    }

    internal void Refresh()
    {
        var rows = AssistantProjection.Rows(_context.Data.Demo ? BoardSample.SettingsClients() : _activity.Clients());
        if (_shown is not null && _shown.SequenceEqual(rows)) return;
        _shown = rows;
        _clients.Children.Clear();
        foreach (var row in rows)
        {
            var name = Field(row.Name, 142);
            name.Foreground = Ink;
            name.TextWrapping = Avalonia.Media.TextWrapping.NoWrap;
            name.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
            var view = Line(34, name, Field(row.LastUsed, 185));
            _clients.Children.Add(view);
            if (row.Action is null) continue;
            var button = Button(row.Action, row.Action switch
            {
                "Set up" => () => SetUp(row),
                "Download .mcpb" => () => _context.Open(SettingsContext.Repository + "/releases/latest/download/eve-board-computer.mcpb"),
                _ => () => _context.Copy(AssistantSetup.CurrentCommand().ShellText)
            }, width: row.Action == "Download .mcpb" ? 136 : 128, height: 28);
            if (row.Cli is not null)
            {
                AutomationProperties.SetName(button, $"Set up {row.Name}");
                button.IsEnabled = !_settingUp.Contains(row.Name);
            }
            view.Children.Add(button);
        }
    }

    private void SetUp(AssistantClientRow row) => _context.Run(async () =>
    {
        if (_context.Data.Demo || !_settingUp.Add(row.Name)) return;
        Rebuild();
        try
        {
            var path = AssistantSetup.FindCli(row.Cli!, Environment.GetEnvironmentVariable("PATH"));
            if (path is null)
            {
                _context.Feedback($"{row.Name} not found");
                return;
            }
            _context.Feedback(null);
            using var process = Process.Start(AssistantSetup.StartInfo(path, AssistantSetup.CurrentCommand(), claude: row.Cli == "claude"));
            if (process is null)
            {
                _context.Feedback("Setup failed");
                return;
            }
            await process.WaitForExitAsync(_context.Stop);
            if (process.ExitCode == 0) _activity.SetUp(row.Name);
            else if (!_context.Stop.IsCancellationRequested) _context.Feedback("Setup failed");
        }
        catch (Win32Exception)
        {
            if (!_context.Stop.IsCancellationRequested) _context.Feedback("Setup failed");
        }
        finally
        {
            _settingUp.Remove(row.Name);
            if (!_context.Stop.IsCancellationRequested) Rebuild();
        }

        void Rebuild()
        {
            _shown = null;
            Refresh();
        }
    });

    private Control Prompts()
    {
        var options = AssistantQuestions.Prompts;
        var arguments = Column();
        var preview = Box("Prompt preview", null, 535, 96);
        preview.IsReadOnly = true;
        preview.IsVisible = _context.Data.Sample == "settings-assistant-prompt";
        preview.Margin = new Thickness(0, 6, 0, 4);
        var show = Button(preview.IsVisible ? "Hide" : "Preview", null, width: 90);
        show.Click += (_, _) =>
        {
            preview.IsVisible = !preview.IsVisible;
            show.Content = preview.IsVisible ? "Hide" : "Preview";
        };
        var copy = Button("Copy", () => _context.Copy(preview.Text ?? ""), width: 90);
        var menu = CenteredPicker("Prompt", options.Select(p => p.ToString()).ToArray(), options[0].ToString(), 184,
            name => SelectPrompt(options.Single(p => p.ToString() == name)));
        menu.MaxDropDownHeight = 152;
        SelectPrompt(options[0]);
        return Card(Line(44, Field("Prompt", 142), menu, show, copy), arguments, preview);

        void SelectPrompt(AssistantPrompt prompt)
        {
            arguments.Children.Clear();
            var fields = AssistantProjection.Fields(prompt);
            var inputs = fields.Select(field => Box(field.Label, null, 386, field.Multiline ? 68 : 25)).ToArray();
            for (var i = 0; i < fields.Length; i++)
            {
                arguments.Children.Add(Line(fields[i].Multiline ? 76 : 35, Field(fields[i].Label, 142), inputs[i]));
                inputs[i].TextChanged += (_, _) => Update();
            }
            Update();

            void Update()
            {
                preview.Text = AssistantProjection.Prompt(prompt, fields, inputs.Select(input => input.Text).ToArray());
                show.IsEnabled = copy.IsEnabled = preview.Text is not null;
            }
        }
    }
}
