using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.WebUi;

/// <summary>
/// A syntax error anywhere in app.js stops the whole page ("connecting..." forever), and no
/// .NET test runs the script. These check the shipped scripts' structure; CI also runs node --check.
/// </summary>
public sealed class WebUiScriptTests
{
    private static IEnumerable<string> ScriptNames() => typeof(WebUiEndpoints).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith("webui/", StringComparison.Ordinal) && name.EndsWith(".js", StringComparison.Ordinal));

    public static TheoryData<string> Scripts() => new(ScriptNames());

    [Fact]
    public void TheAppScript_IsShipped() => Assert.Contains("webui/app.js", ScriptNames());

    [Theory]
    [MemberData(nameof(Scripts))]
    public void ShippedScripts_AreWellFormed(string resource)
    {
        using var stream = typeof(WebUiEndpoints).Assembly.GetManifestResourceStream(resource)!;
        var source = new StreamReader(stream).ReadToEnd();
        Assert.Null(JsSyntaxScanner.FindError(source));
    }

    // The Fight screen's stat grid as fixed in ca6957c, and as it was: one ')' too many after the capacitor stat
    private const string FightGrid = """
        h("div", { class: "grid two" },
          h("section", { class: "card" },
            h("div", { class: "stats" },
              h("div", { class: "stat" }, h("span", { class: "k" }, "Outgoing"), h("span", { class: "v" }, `${f.outgoing_dps}/s`)),
              f.capacitor ? h("div", { class: "stat" }, h("span", { class: "k" }, "Capacitor"),
                h("span", { class: "v " + (f.capacitor.empty_in_s != null && f.capacitor.empty_in_s < 45 ? "bad" : "") },
                  `${f.capacitor.pct}%${f.capacitor.empty_in_s != null ? ` · ${f.capacitor.empty_in_s}s` : ""}`)) : null)),
          h("section", { class: "card" }, h("h2", {}, "On you")));
        """;

    [Fact]
    public void FightGrid_AsFixed_IsWellFormed() => Assert.Null(JsSyntaxScanner.FindError(FightGrid));

    [Fact]
    public void FightGrid_WithTheExtraParenthesisFromCa6957c_IsCaught()
    {
        var broken = FightGrid.Replace(": \"\"}`)) : null)),", ": \"\"}`)) : null))),");
        Assert.NotEqual(FightGrid, broken);
        Assert.Contains("unexpected ')'", JsSyntaxScanner.FindError(broken));
    }

    [Theory]
    [InlineData("""const a = s.replace(/[/)]+/g, "x").replace(/\//, "y");""")]       // regex with / and ) inside
    [InlineData("""const r = a / b / (c) / d[0];""")]                                // division, not regex
    [InlineData("""if (x) return /^\s*\(/.test(y);""")]                             // regex after return
    [InlineData("""f(")]}", '({[', `}${"{"}`); // ) ] }""")]                       // brackets in strings and comments
    [InlineData("""const t = `a ${b ? `c ${d({ e: [1] })}` : ""} f`; /* ( */""")]  // nested templates
    [InlineData("""const o = { a: () => { return [1.5, x$_2]; } };""")]
    public void WellFormed_IsAccepted(string js) => Assert.Null(JsSyntaxScanner.FindError(js));

    [Theory]
    [InlineData("""f(a, b));""", "unexpected ')'")]
    [InlineData("""const x = [1, 2);""", "unexpected ')'")]
    [InlineData("""h("div", {}, `x ${y`);""", "unclosed")]
    [InlineData("""const t = `never closed;""", "unclosed template literal")]
    [InlineData("""const s = "never closed;""", "unclosed string")]
    [InlineData("""function f() { if (x) {}""", "unclosed '{'")]
    [InlineData("""/* never closed""", "unclosed comment")]
    public void Broken_IsCaught(string js, string expected)
        => Assert.Contains(expected, JsSyntaxScanner.FindError(js));
}
