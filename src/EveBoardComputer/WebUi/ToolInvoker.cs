using System.Reflection;
using System.Text.Json;
using EveBoardComputer.Tools;

namespace EveBoardComputer.WebUi;

/// <summary>
/// Runs the MCP tools in-process for the web control center: services come from the app's
/// container, the rest from the request's JSON. Only tools used by a page are available.
/// <see cref="ToolSafety.InGameAction"/> needs explicit confirmation.
/// </summary>
internal sealed class ToolInvoker
{
    internal const string OpenWindow = "eve_open_window";

    private static readonly HashSet<string> PageTools =
    [
        "eve_briefing", "eve_dscan", "eve_intel_pilots", "eve_route_danger", "eve_hot_systems", "eve_contract_deals",
        "eve_me_overview", "eve_me_skills", "eve_me_wallet", "eve_me_orders", "eve_me_industry",
        "eve_me_planets", "eve_me_ships", "eve_opportunities", "eve_history", OpenWindow
    ];

    internal sealed record Tool(string Name, bool Action, MethodInfo Method);
    private readonly IServiceProvider _services;
    private readonly IReadOnlyDictionary<string, Tool> _tools;

    public ToolInvoker(IServiceProvider services)
    {
        _services = services;
        _tools = Discover(t => services.GetService(t) is not null).ToDictionary(t => t.Name);
    }

    /// <param name="isService">Whether a parameter type comes from the container.</param>
    internal static List<Tool> Discover(Func<Type, bool> isService)
    {
        var tools = new List<Tool>();
        foreach (var (name, m) in ToolSafetyAttribute.ToolMethods)
        {
            var safety = ToolSafetyAttribute.Of(m);
            if (!PageTools.Contains(name) || safety == ToolSafety.Blocked || !m.IsStatic || !m.IsPublic) continue;
            if (m.ReturnType != typeof(Task<string>)) continue;
            if (m.GetParameters().Any(p => !p.HasDefaultValue && p.ParameterType != typeof(CancellationToken)
                && !IsSimple(p.ParameterType) && !isService(p.ParameterType))) continue;
            tools.Add(new Tool(name, safety == ToolSafety.InGameAction, m));
        }
        return tools;
    }

    private static bool IsSimple(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        return t == typeof(string) || t == typeof(bool) || t == typeof(int) || t == typeof(long) || t == typeof(double);
    }

    private static string TypeName(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        return t == typeof(string) ? "string" : t == typeof(bool) ? "boolean" : t == typeof(double) ? "number" : "integer";
    }

    /// <summary>Run a tool and return its answer and whether the run failed.</summary>
    public ValueTask<(string Result, bool Failed)> InvokeAsync(string name, JsonElement args, bool confirmed, CancellationToken ct)
    {
        if (!_tools.TryGetValue(name, out var tool))
            throw new KeyNotFoundException($"No tool '{name}' is available here.");
        if (tool.Action && !confirmed)
            throw new InvalidOperationException("Confirm the action first.");
        var values = new List<object?>();
        foreach (var p in tool.Method.GetParameters())
        {
            if (p.ParameterType == typeof(CancellationToken)) { values.Add(ct); continue; }
            if (_services.GetService(p.ParameterType) is { } service) { values.Add(service); continue; }
            var given = args.ValueKind == JsonValueKind.Object ? Find(args, p.Name!) : null;
            if (given is { } g && g.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                && !(g.ValueKind == JsonValueKind.String && g.GetString() is "" && p.HasDefaultValue))
                values.Add(Convert(g, p.ParameterType, p.Name!));
            else if (p.HasDefaultValue)
                values.Add(p.DefaultValue);
            else
                throw new ArgumentException($"{p.Name} is required.");
        }
        return ToolRunner.WithErrorTrackingAsync(() => new ValueTask<string>((Task<string>)tool.Method.Invoke(null, values.ToArray())!));
    }

    private static JsonElement? Find(JsonElement args, string name)
        => args.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: not JsonValueKind.Undefined } hit
            ? hit.Value : null;

    internal static object? Convert(JsonElement v, Type type, string name)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        try
        {
            if (t == typeof(string)) return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
            var text = v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : v.GetRawText();
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (t == typeof(bool)) return text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1" || text.Equals("on", StringComparison.OrdinalIgnoreCase);
            if (t == typeof(int)) return int.Parse(text, inv);
            if (t == typeof(long)) return long.Parse(text, inv);
            if (t == typeof(double)) return double.Parse(text.Replace("_", ""), inv);
        }
        catch (FormatException)
        {
        }
        catch (OverflowException)
        {
        }
        throw new ArgumentException($"{name}: '{v}' is not a valid {TypeName(type)}.");
    }
}
