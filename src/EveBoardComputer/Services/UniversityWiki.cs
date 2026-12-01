using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveBoardComputer.Services;

internal static class UniversityWiki
{
    private const string Api = "https://wiki.eveuniversity.org/api.php";
    internal static string Url(string title) => "https://wiki.eveuniversity.org/" + Uri.EscapeDataString(title.Replace(' ', '_'));
    internal sealed record Article(string Title, string Text, string? Revised);

    internal static async Task<string[]> Search(HttpClient http, string query, CancellationToken ct)
    {
        var q = Uri.EscapeDataString(query.Trim());
        var titles = new List<string>();
        using var open = JsonDocument.Parse(await http.GetStringAsync($"{Api}?action=opensearch&search={q}&limit=5&format=json", ct));
        if (open.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Wiki title search unavailable.");
        if (open.RootElement.GetArrayLength() > 1)
            titles.AddRange(open.RootElement[1].EnumerateArray().Select(t => t.GetString()!).OfType<string>());
        using var search = JsonDocument.Parse(await http.GetStringAsync($"{Api}?action=query&list=search&srsearch={q}&srwhat=text&srlimit=5&format=json", ct));
        if (!search.RootElement.TryGetProperty("query", out var results)) throw new InvalidDataException("Wiki text search unavailable.");
        titles.AddRange(results.GetProperty("search").EnumerateArray().Select(r => r.GetProperty("title").GetString()!));
        return titles.Distinct().ToArray();
    }

    internal static async Task<Article[]> Read(HttpClient http, string title, CancellationToken ct)
    {
        var query = Uri.EscapeDataString(title);
        using var article = JsonDocument.Parse(await http.GetStringAsync(
            $"{Api}?action=query&prop=extracts|revisions&rvprop=timestamp&explaintext=1&redirects=1&titles={query}&format=json", ct));
        var result = new List<Article>();
        if (!article.RootElement.TryGetProperty("query", out var resultPages) || !resultPages.TryGetProperty("pages", out var pages))
            throw new InvalidDataException("Wiki extract unavailable.");
        foreach (var page in pages.EnumerateObject().Select(p => p.Value))
        {
            if (!page.TryGetProperty("extract", out var ex) || ex.GetString() is not { Length: > 0 } text) continue;
            var revised = page.TryGetProperty("revisions", out var rev) && rev.GetArrayLength() > 0
                ? rev[0].GetProperty("timestamp").GetString() : null;
            result.Add(new(page.GetProperty("title").GetString()!, Regex.Replace(text, @"\n{3,}", "\n\n").Trim(), revised?.Split('T')[0]));
        }
        return result.ToArray();
    }
}
