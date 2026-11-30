using System.Reflection;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>What running a tool can change. The one source for both surfaces: the MCP tool hints and the web page's rules.</summary>
public enum ToolSafety
{
    /// <summary>Only reads (ESI, static data, logs, the engine's state). MCP: read-only hint. Web: runs directly.</summary>
    ReadOnly,

    /// <summary>
    /// Changes the board computer's own state on this PC (a red-list entry, the armed mission), nothing in game.
    /// MCP: not read-only, not destructive. Web: runs directly.
    /// </summary>
    LocalChange,

    /// <summary>Changes something in game (autopilot, a window, a saved fit). MCP: not read-only. Web: only after the pilot confirms.</summary>
    InGameAction,

    /// <summary>
    /// Never from the web page: sends things in the pilot's name (mail, contacts, fleet), logs in or out,
    /// or changes settings that have their own pages. MCP: not read-only, destructive unless stated otherwise.
    /// </summary>
    Blocked
}

/// <summary>
/// The safety of a tool (on the method) or of every tool in a tool class (on the class; a method's own
/// attribute wins). A tool without one counts as <see cref="ToolSafety.Blocked"/> on the web page.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false)]
public sealed class ToolSafetyAttribute(ToolSafety safety) : Attribute
{
    public ToolSafety Safety { get; } = safety;

    public bool Idempotent { get; set; }

    private bool? _destructive;

    /// <summary>The MCP destructive hint; by default true only for <see cref="ToolSafety.Blocked"/>.</summary>
    public bool Destructive
    {
        get => _destructive ?? Safety == ToolSafety.Blocked;
        set => _destructive = value;
    }

    /// <summary>The attribute that applies to a tool method, or null when neither it nor its class has one.</summary>
    public static ToolSafetyAttribute? For(MethodInfo method)
        => method.GetCustomAttribute<ToolSafetyAttribute>() ?? method.DeclaringType?.GetCustomAttribute<ToolSafetyAttribute>();

    /// <summary>The safety of a tool method (<see cref="ToolSafety.Blocked"/> when unmarked: fail closed).</summary>
    public static ToolSafety Of(MethodInfo method) => For(method)?.Safety ?? ToolSafety.Blocked;

    /// <summary>Every MCP tool method in the app, by tool name.</summary>
    public static IReadOnlyDictionary<string, MethodInfo> ToolMethods { get; } = typeof(ToolSafetyAttribute).Assembly.GetTypes()
        .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
        .Where(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name is not null)
        .ToDictionary(m => m.GetCustomAttribute<McpServerToolAttribute>()!.Name!);

    /// <summary>Set the MCP hints of a created tool from its <see cref="ToolSafetyAttribute"/>.</summary>
    public static McpServerTool Annotate(McpServerTool tool)
    {
        if (!ToolMethods.TryGetValue(tool.ProtocolTool.Name, out var method) || For(method) is not { } safety)
            return tool;
        var hints = tool.ProtocolTool.Annotations ??= new ModelContextProtocol.Protocol.ToolAnnotations();
        hints.ReadOnlyHint = safety.Safety == ToolSafety.ReadOnly;
        if (safety.Idempotent) hints.IdempotentHint = true;
        hints.DestructiveHint = safety.Safety != ToolSafety.ReadOnly && safety.Destructive;
        return tool;
    }
}
