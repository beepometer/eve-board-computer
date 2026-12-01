using System.Reflection;
using System.Reflection.Emit;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests;

/// <summary>
/// Dependency direction: Tools → Services ← Computer. The board computer engine
/// (EveBoardComputer.Computer) works on services, models and static data; the MCP tools are a
/// projection on top and the engine never calls into them (no tool output parsed at runtime,
/// no tool type in the engine's signatures). Checked on the compiled assembly: signatures,
/// fields, attributes, locals and every type, method and field the IL touches, including
/// lambdas and async state machines.
/// </summary>
public sealed class ArchitectureTests
{
    private const string Engine = "EveBoardComputer.Computer";
    private const string Tools = "EveBoardComputer.Tools";

    /// <summary>
    /// Engine types allowed to use a tool type, with the reason. Keep it empty; an entry needs a
    /// reason in the issue tracker, not just here.
    /// </summary>
    private static readonly Dictionary<string, string> Allowed = new();

    [Theory]
    [InlineData(Engine)]
    [InlineData("EveBoardComputer.Services")]
    public void LowerLayers_DoNotReferenceTools(string layer)
    {
        var offending = References(typeof(BoardComputer).Assembly, layer, Tools)
            .Where(r => !Allowed.ContainsKey(r.From))
            .Select(r => $"{r.From} -> {r.To}")
            .Distinct().Order().ToList();
        Assert.True(offending.Count == 0, $"{layer} references tool types:\n" + string.Join("\n", offending));
    }

    [Fact]
    public void Scanner_FindsReferences()
    {
        // The tools reference each other (ToolRunner): proves the scan sees IL and signatures at all
        Assert.Contains(References(typeof(BoardComputer).Assembly, Tools, Tools), r => r.To.EndsWith(".ToolRunner"));
    }

    /// <summary>Every (type in <paramref name="fromNs"/>, referenced type in <paramref name="toNs"/>) pair.</summary>
    internal static List<(string From, string To)> References(Assembly assembly, string fromNs, string toNs)
    {
        var found = new List<(string, string)>();
        foreach (var type in assembly.GetTypes().Where(t => InNamespace(t, fromNs)))
        {
            var seen = new HashSet<Type>();
            void Add(Type? t)
            {
                if (t is null || !seen.Add(t)) return;
                if (t.HasElementType) Add(t.GetElementType());
                if (t.IsGenericType && !t.IsGenericTypeDefinition)
                {
                    Add(t.GetGenericTypeDefinition());
                    foreach (var a in t.GetGenericArguments()) Add(a);
                }
                if (!t.IsGenericParameter && InNamespace(t, toNs))
                    found.Add((Outer(type).FullName!, t.FullName ?? t.Name));
            }
            void Member(MemberInfo? m)
            {
                switch (m)
                {
                    case Type t: Add(t); break;
                    case FieldInfo f: Add(f.DeclaringType); Add(f.FieldType); break;
                    case MethodBase mb:
                        Add(mb.DeclaringType);
                        if (mb is MethodInfo mi) { Add(mi.ReturnType); if (mi.IsGenericMethod) foreach (var a in mi.GetGenericArguments()) Add(a); }
                        foreach (var p in mb.GetParameters()) Add(p.ParameterType);
                        break;
                }
            }
            void Attributes(IEnumerable<CustomAttributeData> attrs)
            {
                foreach (var a in attrs)
                {
                    Add(a.AttributeType);
                    foreach (var arg in a.ConstructorArguments.Concat(a.NamedArguments.Select(n => n.TypedValue)))
                        if (arg.Value is Type tv) Add(tv);
                }
            }

            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            Add(type.BaseType);
            foreach (var i in type.GetInterfaces()) Add(i);
            Attributes(type.CustomAttributes);
            foreach (var f in type.GetFields(all)) { Add(f.FieldType); Attributes(f.CustomAttributes); }
            foreach (var p in type.GetProperties(all)) { Add(p.PropertyType); Attributes(p.CustomAttributes); }
            foreach (var e in type.GetEvents(all)) Add(e.EventHandlerType);
            foreach (var m in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
            {
                Member(m);
                Attributes(m.CustomAttributes);
                var body = m.GetMethodBody();
                if (body is null) continue;
                foreach (var local in body.LocalVariables) Add(local.LocalType);
                foreach (var token in Tokens(body.GetILAsByteArray() ?? []))
                {
                    MemberInfo? target;
                    try
                    {
                        target = m.Module.ResolveMember(token,
                            type.IsGenericType ? type.GetGenericArguments() : null,
                            m.IsGenericMethod ? m.GetGenericArguments() : null);
                    }
                    catch (ArgumentException ex)
                    {
                        throw new InvalidOperationException($"Cannot resolve token {token:x8} in {type.FullName}.{m.Name}", ex);
                    }
                    Member(target);
                }
            }
        }
        return found;
    }

    private static bool InNamespace(Type t, string ns) => Outer(t).Namespace is { } n && (n == ns || n.StartsWith(ns + "."));

    /// <summary>Nested types (lambdas' closures, async state machines) belong to their outermost type.</summary>
    private static Type Outer(Type t)
    {
        while (t.DeclaringType is { } d) t = d;
        return t;
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    /// <summary>The metadata tokens (types, methods, fields) an IL body uses.</summary>
    private static IEnumerable<int> Tokens(byte[] il)
    {
        var i = 0;
        while (i < il.Length)
        {
            short value = il[i++];
            if (value == 0xFE) value = unchecked((short)(0xFE00 | il[i++]));
            var op = OpCodesByValue[value];
            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    i += 1;
                    break;
                case OperandType.InlineVar:
                    i += 2;
                    break;
                case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineType:
                    yield return BitConverter.ToInt32(il, i);
                    i += 4;
                    break;
                case OperandType.InlineSwitch:
                    var n = BitConverter.ToInt32(il, i);
                    i += 4 + 4 * n;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    i += 8;
                    break;
                default: // InlineI, InlineBrTarget, InlineSig, InlineString, ShortInlineR
                    i += 4;
                    break;
            }
        }
    }
}
