using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using EveBoardComputer.Tools;

namespace EveBoardComputer.WebUi;

/// <summary>
/// Runs the MCP tools in-process for the web control center: services come from the app's
/// container, the rest from the request's JSON. What may run comes from each tool's
/// <see cref="ToolSafetyAttribute"/> (the same source as the MCP hints): <see cref="ToolSafety.Blocked"/>
/// tools (and unmarked ones) are not offered; <see cref="ToolSafety.InGameAction"/> needs an explicit
/// confirmation from the page.
/// </summary>
public sealed class ToolInvoker
{
    public sealed record Param(string Name, string Type, bool Required, object? Default, string? Description);
    public sealed record Tool(string Name, string Description, bool Action, List<Param> Params, MethodInfo Method);

    private readonly IServiceProvider _services;
    public IReadOnlyDictionary<string, Tool> Tools { get; }

    public ToolInvoker(IServiceProvider services)
    {
        _services = services;
        Tools = Discover(t => services.GetService(t) is not null)
            .ToDictionary(t => t.Name);
    }

    /// <param name="isService">Whether a parameter type comes from the container.</param>
    internal static List<Tool> Discover(Func<Type, bool> isService)
    {
        var tools = new List<Tool>();
        foreach (var (name, m) in ToolSafetyAttribute.ToolMethods)
        {
            var safety = ToolSafetyAttribute.Of(m);
            if (safety == ToolSafety.Blocked || !m.IsStatic || !m.IsPublic) continue;
            if (m.ReturnType != typeof(Task<string>)) continue;
            var ps = new List<Param>();
            var usable = true;
            foreach (var p in m.GetParameters())
            {
                if (p.ParameterType == typeof(CancellationToken) || isService(p.ParameterType)) continue;
                if (!IsSimple(p.ParameterType))
                {
                    if (!p.HasDefaultValue) usable = false;
                    continue;
                }
                ps.Add(new Param(p.Name!, TypeName(p.ParameterType), !p.HasDefaultValue, p.HasDefaultValue ? p.DefaultValue : null,
                    p.GetCustomAttribute<DescriptionAttribute>()?.Description));
            }
            if (usable)
                tools.Add(new Tool(name, m.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "", safety == ToolSafety.InGameAction, ps, m));
        }
        return tools.OrderBy(t => t.Name).ToList();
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
        if (!Tools.TryGetValue(name, out var tool))
            throw new KeyNotFoundException($"No tool '{name}' is available here.");
        if (tool.Action && !confirmed)
            throw new InvalidOperationException($"{name} changes something in game: confirm it first.");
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
