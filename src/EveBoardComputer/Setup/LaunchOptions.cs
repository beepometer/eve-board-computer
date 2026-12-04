namespace EveBoardComputer.Setup;

internal enum LaunchMode { Desktop, Computer, Mcp, PairPhone, RenderDesktop, RenderWeb, ServeWeb }

internal sealed record LaunchOptions(LaunchMode Mode, string? Folder, int Minutes, bool OnDemand, string[] Configuration)
{
    internal static LaunchOptions Parse(string[] args, bool graphical, bool redirected)
    {
        LaunchMode? mode = null;
        string? folder = null;
        int minutes = 10;
        bool onDemand = false;
        var configuration = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--on-demand") { onDemand = true; continue; }
            LaunchMode? selected = arg switch
            {
                "--desktop" => LaunchMode.Desktop, "--computer" => LaunchMode.Computer, "--mcp" => LaunchMode.Mcp,
                "--pair-phone" => LaunchMode.PairPhone, "--render-desktop" => LaunchMode.RenderDesktop,
                "--render-web" => LaunchMode.RenderWeb, "--serve-web" => LaunchMode.ServeWeb, _ => null
            };
            if (selected is null)
            {
                if (arg.StartsWith("--") && !arg.Contains('=') && !arg.Contains(':') &&
                    arg is not ("--DataPath" or "--contentRoot" or "--environment" or "--urls"))
                    throw new ArgumentException($"Unknown option {arg}.");
                configuration.Add(arg);
                continue;
            }
            // The explicit desktop flag can also accompany its headless renderer.
            if (mode == LaunchMode.RenderDesktop && selected == LaunchMode.Desktop) continue;
            if (mode is not null && !(mode == LaunchMode.Desktop && selected == LaunchMode.RenderDesktop))
                throw new ArgumentException("Choose one application mode.");
            mode = selected;
            var next = args.ElementAtOrDefault(i + 1);
            if (selected is LaunchMode.RenderDesktop or LaunchMode.RenderWeb)
            {
                if (next is not null && !next.StartsWith("--")) folder = args[++i];
                else if (selected == LaunchMode.RenderDesktop) throw new ArgumentException($"{arg} requires an output folder.");
                else folder = Environment.CurrentDirectory;
            }
            else if (selected == LaunchMode.ServeWeb && next is not null && !next.StartsWith("--"))
            {
                if (!int.TryParse(args[++i], out minutes)) throw new ArgumentException("--serve-web expects a duration in minutes.");
            }
        }
        mode ??= redirected ? LaunchMode.Mcp : graphical ? LaunchMode.Desktop : LaunchMode.Computer;
        if (onDemand && mode != LaunchMode.Computer) throw new ArgumentException("--on-demand requires --computer.");
        return new(mode.Value, folder, minutes, onDemand, configuration.ToArray());
    }
}
