using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    internal const string AssistantSection = "Assistant";
    private static readonly DateTimeOffset DemoAssistantTime = new(2026, 11, 30, 9, 56, 0, TimeSpan.Zero);
    private bool _demoAssistantPrompt;

    internal void ShowAssistantPromptDemo()
    {
        _demoAssistantPrompt = true;
        ShowSetting(AssistantSection);
        _demoAssistantPrompt = false;
    }

    private Control AssistantSettings()
    {
        var body = Column();
        var card = Column(card: true);
        var service = _services.GetRequiredService<AssistantActivity>();
        var exe = Application.ExecutablePath;
        body.Controls.Add(card);
        card.Controls.Add(Row(Cell("Client", 142), Cell("Status", 114), Cell("Last used · UTC", 145)));
        var rows = Column();
        card.Controls.Add(rows);
        List<AssistantClient>? displayed = null;
        RefreshClients();
        _refreshPage = RefreshClients;
        body.Controls.Add(AssistantPrompts());
        body.Controls.Add(AssistantWrites());
        return body;

        void RefreshClients()
        {
            var clients = _computer.IsDemo
                ? new List<AssistantClient>
                {
                    new("Claude Code", null), new("Codex", DemoAssistantTime.AddMinutes(-12)),
                    new("MCP Inspector", DemoAssistantTime.AddDays(-1))
                }
                : service.Clients();
            if (displayed is not null && displayed.SequenceEqual(clients)) return;
            var refresh = displayed is not null;
            displayed = clients;
            rows.SuspendLayout();
            foreach (Control row in rows.Controls.Cast<Control>().ToArray()) row.Dispose();

            AddClient("Claude Code", SetupButton("Claude Code", "claude"));
            AddClient("Claude Desktop", Action("Download .mcpb", () =>
                Open(TrayApp.RepoUrl + "/releases/latest/download/eve-board-computer.mcpb"), 128));
            AddClient("Codex", SetupButton("Codex", "codex"));
            foreach (var client in clients.Where(c => c.Name is not ("Claude Code" or "Claude Desktop" or "Codex")).OrderBy(c => c.Name))
                AddClient(client.Name, null);
            AddClient("Other MCP client", Action("Copy command", () =>
            {
                Clipboard.SetText($"\"{exe}\" --mcp");
                Feedback("Copied", Theme.Good);
            }, 128), generic: true);
            rows.ResumeLayout();

            void AddClient(string name, Button? setup, bool generic = false)
            {
                var client = clients.FirstOrDefault(c => c.Name == name);
                var last = client?.LastUsed;
                var row = Row(Cell(name, 142).Also(l => { l.ForeColor = Theme.Text; l.AutoEllipsis = true; }),
                    Cell(generic ? "" : client is null ? "—" : "Configured", 114)
                        .Also(l => { if (client is not null) l.ForeColor = Theme.Good; }),
                    Cell(generic ? "" : last is { } at ? EveTime.Stamp(at.UtcDateTime) : client is null ? "—" : "Never", 145));
                if (setup is not null)
                {
                    setup.Height = 28;
                    setup.Margin = new Padding(0, 2, 8, 2);
                    row.Controls.Add(setup);
                }
                if (refresh)
                {
                    row.Scale(new SizeF(S, S));
                    Theme.Apply(row);
                }
                rows.Controls.Add(row);
            }
        }

        static Label Cell(string text, int width) => Field(text, width).Also(l =>
        {
            l.Height = 28;
            l.Margin = new Padding(0, 2, 8, 2);
        });

        Button SetupButton(string label, string cli)
        {
            var button = ActionButton("Set up", 128);
            button.AccessibleName = $"Set up {label}";
            BindAction(button, async () =>
            {
                if (_computer.IsDemo) return;
                var path = AssistantSetup.FindCli(cli, Environment.GetEnvironmentVariable("PATH"));
                if (path is null)
                {
                    Feedback($"{label} not found", Theme.Warn);
                    return;
                }

                button.Enabled = false;
                Feedback(null);
                try
                {
                    using var process = Process.Start(AssistantSetup.StartInfo(path, exe, claude: cli == "claude"));
                    if (process is null) Feedback("Setup failed", Theme.Bad);
                    else
                    {
                        await process.WaitForExitAsync(_lifetime.Token);
                        if (process.ExitCode == 0)
                        {
                            service.SetUp(label);
                            if (!button.IsDisposed) RefreshClients();
                        }
                        else if (!button.IsDisposed) Feedback("Setup failed", Theme.Bad);
                    }
                }
                catch (Win32Exception)
                {
                    if (!button.IsDisposed) Feedback("Setup failed", Theme.Bad);
                }
                finally { if (!button.IsDisposed) button.Enabled = true; }
            });
            return button;
        }
    }

    private Control AssistantPrompts()
    {
        var card = Column(card: true);
        var menu = new ComboBox
        {
            AccessibleName = "Prompt", DropDownStyle = ComboBoxStyle.DropDownList, Width = 184,
            Margin = new Padding(0, 8, 8, 4)
        };
        menu.Items.AddRange(AssistantQuestions.Prompts.Cast<object>().ToArray());
        var arguments = Column();
        var preview = Input("Prompt preview", width: 552);
        preview.Multiline = true;
        preview.ReadOnly = true;
        preview.ScrollBars = ScrollBars.Vertical;
        preview.Height = 96;
        preview.Visible = _demoAssistantPrompt;
        var copy = Action("Copy", () =>
        {
            Clipboard.SetText(preview.Text);
            Feedback("Copied", Theme.Good);
        }, 90);
        var show = ActionButton(_demoAssistantPrompt ? "Hide" : "Preview", 90);
        show.Click += (_, _) =>
        {
            preview.Visible = !preview.Visible;
            show.Text = preview.Visible ? "Hide" : "Preview";
        };
        card.Controls.Add(Row(Field("Prompt", 142), menu, show, copy));
        card.Controls.Add(arguments);
        card.Controls.Add(preview);
        menu.SelectedIndexChanged += (_, _) => SelectPrompt();
        menu.SelectedIndex = 0;
        return card;

        void SelectPrompt()
        {
            foreach (Control control in arguments.Controls.Cast<Control>().ToArray()) control.Dispose();
            var prompt = (AssistantPrompt)menu.SelectedItem!;
            var parameters = prompt.Method.GetParameters();
            var inputs = new TextBox[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
            {
                var name = parameters[i].Name!;
                var label = name == "eft" ? "EFT" : char.ToUpperInvariant(name[0]) + name[1..];
                var box = Input(label, width: 386);
                if (name is "eft" or "evidence" or "local")
                {
                    box.Multiline = true;
                    box.ScrollBars = ScrollBars.Vertical;
                    box.Height = 68;
                }
                box.TextChanged += (_, _) => RefreshPrompt();
                inputs[i] = box;
                arguments.Controls.Add(Row(Field(label, 142), box));
                Theme.Apply(box);
            }
            RefreshPrompt();

            void RefreshPrompt()
            {
                var values = inputs.Select(input => string.IsNullOrWhiteSpace(input.Text) ? null : input.Text).ToArray();
                var ready = !parameters.Where((p, i) => values[i] is null && !p.IsOptional).Any();
                preview.Text = ready ? prompt.Text(values) : "";
                show.Enabled = copy.Enabled = ready;
            }
        }
    }

    private Control AssistantWrites()
    {
        var writes = Column(card: true);
        var allowed = _computer.Config.AllowAssistantWrites;
        writes.Controls.Add(Toggle("Allow mail, contact, fleet and calendar writes", allowed, enabled =>
        {
            if (!Set(c => c.AllowAssistantWrites = enabled)) return false;
            ShowSetting(AssistantSection);
            return true;
        }));
        if (!allowed) return writes;

        IReadOnlyList<StoredCharacter> pilots = _computer.IsDemo ? [] : _sso.Characters;
        var scopes = _sso.RequestedAssistantScopes;
        if (pilots.Count == 0)
            writes.Controls.Add(Action("Grant EVE access", LoginAsync));
        else
            foreach (var pilot in pilots.Where(p => scopes.Except(p.Scopes).Any()))
                writes.Controls.Add(Row(Field(pilot.Name, 170), Action("Grant EVE access", async () =>
                {
                    if (await GrantAsync(pilot, scopes)) ShowSetting(AssistantSection);
                })));
        return writes;
    }
}
