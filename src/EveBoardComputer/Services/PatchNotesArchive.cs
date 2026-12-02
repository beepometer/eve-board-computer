using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Services;

internal sealed record PatchParagraph(string Date, string Anchor, string Section, string Text);
internal sealed record PatchArticle(string Url, string Modified, string Version, PatchParagraph[] Paragraphs);

/// <summary>CCP updates release pages in place. The sitemap stamp identifies the document,
/// while each dated heading identifies when an individual change reached Tranquility.</summary>
internal static partial class PatchNotesParser
{
    internal const string Root = "https://www.eveonline.com";
    internal const string Index = Root + "/sitemap.xml";

    internal static IEnumerable<(string Url, string Modified)> Links(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("Empty CCP sitemap.");
        XNamespace ns = root.Name.Namespace;
        return root.Elements().Select(e => ((string?)e.Element(ns + "loc") ?? "", (string?)e.Element(ns + "lastmod") ?? ""));
    }

    internal static PatchArticle Parse(string url, string modified, string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var main = doc.DocumentNode.SelectSingleNode("//main") ?? doc.DocumentNode;
        var title = Clean(main.SelectSingleNode(".//h1")?.InnerText ?? "");
        var version = Regex.Match(title, @"\b\d{2}\.\d{2}\b").Value;
        // CCP uses soft breaks inside some bullets and cells in its balance tables.
        foreach (var br in main.Descendants("br").ToArray()) br.ParentNode?.ReplaceChild(doc.CreateTextNode(" "), br);
        foreach (var cell in main.Descendants().Where(n => n.Name is "td" or "th").ToArray())
            cell.AppendChild(doc.CreateTextNode(" "));
        var rows = new List<PatchParagraph>();
        string date = "", anchor = "", section = "";
        var first = main.Descendants().FirstOrDefault(n => IsHeading(n) && HeadingDate(n) is not null)
            ?? throw new InvalidDataException("No dated release headings on " + url);
        // Old articles use a Markdown container; new ones use Contentful rich text.
        var body = first.Ancestors().FirstOrDefault(n => n.GetClasses().Any(c =>
            c.StartsWith("NewsDetail_content", StringComparison.Ordinal) || c.StartsWith("RichText_richtext", StringComparison.Ordinal)))
            ?? first.ParentNode ?? main;
        foreach (var node in body.Descendants())
        {
            if (IsHeading(node))
            {
                if (HeadingDate(node) is { } released)
                {
                    date = released;
                    anchor = node.GetAttributeValue("id", "");
                    section = "";
                }
                else section = Clean(node.InnerText).TrimEnd(':');
                continue;
            }
            if (date.Length == 0 || node.Name is not ("p" or "li" or "tr")
                || node.Ancestors().Any(n => n.Name is "li" or "tr")) continue;

            // A nested bullet often qualifies its parent (exceptions, limits, or units).
            // Keep the parent with each child, without concatenating a whole list into one hit.
            if (node.Name == "li") AddBullet(node, "");
            else Add(Clean(node.InnerText));
        }
        if (rows.Count == 0) throw new InvalidDataException("No dated patch paragraphs on " + url);
        return new(url, modified, version.Length > 0 ? version : title, rows.Distinct().ToArray());

        void AddBullet(HtmlNode node, string parent)
        {
            string own = Clean(string.Join(" ", node.ChildNodes.Where(n => n.Name is not ("ul" or "ol")).Select(n => n.InnerText)));
            var text = (parent + " " + own).Trim();
            var children = node.ChildNodes.Where(n => n.Name is "ul" or "ol").SelectMany(n => n.Elements("li")).ToArray();
            if (children.Length == 0) Add(text);
            foreach (var child in children) AddBullet(child, text);
        }
        void Add(string text)
        {
            if (text.Length > 3) rows.Add(new(date, anchor, section, text));
        }
    }

    private static bool IsHeading(HtmlNode node) => node.Name is "h1" or "h2" or "h3" or "h4" or "h5";
    private static string? HeadingDate(HtmlNode node)
    {
        var match = DatedHeading().Match(Clean(node.InnerText));
        return match.Success && DateOnly.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? match.Groups[1].Value : null;
    }
    private static string Clean(string html) => Whitespace().Replace(WebUtility.HtmlDecode(html), " ").Trim();

    [GeneratedRegex(@"^Patch Notes (?:for\s+)?(\d{4}-\d{2}-\d{2})", RegexOptions.IgnoreCase)]
    private static partial Regex DatedHeading();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

internal sealed class PatchNotesArchive(IHttpClientFactory factory, DataPathOptions paths, TimeProvider clock,
    ILogger<PatchNotesArchive> log)
{
    private sealed record ParseFailure(string Modified, DateTimeOffset Attempted);
    private sealed record Snapshot(DateTimeOffset Checked, PatchArticle[] Articles, Dictionary<string, ParseFailure> Failures);
    private const string CoverageWarning = "Some patch pages could not be indexed.";
    private readonly SemaphoreSlim _gate = new(1);
    private readonly string _path = Path.Combine(paths.Root, "patch-notes-v2.json");
    private Snapshot? _cache;
    private DateTimeOffset _retry;
    private string? _warning;

    internal async Task<(PatchArticle[] Articles, string? Warning)> ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache is null && File.Exists(_path))
            {
                try
                {
                    await using var file = File.OpenRead(_path);
                    var saved = await JsonSerializer.DeserializeAsync<Snapshot>(file, cancellationToken: ct);
                    if (saved is not null)
                    {
                        _cache = saved;
                        if (saved.Failures.Count > 0) _warning = CoverageWarning;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                { log.LogWarning(ex, "Could not read the patch history cache"); }
            }
            _cache ??= new(DateTimeOffset.MinValue, [], []);
            var now = clock.GetUtcNow();
            if (_cache.Checked.AddDays(1) <= now && _retry <= now)
            {
                var articles = _cache.Articles.ToDictionary(a => a.Url);
                var failures = new Dictionary<string, ParseFailure>(_cache.Failures);
                var end = DateTimeOffset.MinValue;
                _warning = null;
                try
                {
                    using var http = ThirdPartyHttp.Create(factory);
                    var index = PatchNotesParser.Links(await http.GetStringAsync(PatchNotesParser.Index, ct));
                    var maps = index.Where(e => Regex.IsMatch(e.Url,
                        @"^https://www\.eveonline\.com/sitemap-news-(\d{4})\.xml$") &&
                        string.CompareOrdinal(e.Url[^8..^4], "2023") >= 0).OrderByDescending(e => e.Url).ToArray();
                    if (!maps.Any(e => e.Url.EndsWith("-2023.xml", StringComparison.Ordinal)))
                        throw new InvalidDataException("CCP's 2023 news sitemap is missing.");
                    var seen = new HashSet<string>();
                    var missingPage = false;
                    foreach (var map in maps)
                    {
                        var pages = PatchNotesParser.Links(await http.GetStringAsync(map.Url, ct))
                            .Where(e => Regex.IsMatch(e.Url, @"^https://www\.eveonline\.com/news/view/patch-notes-[a-z0-9-]+$"));
                        foreach (var page in pages)
                        {
                            if (!seen.Add(page.Url)) continue;
                            if (page.Modified.Length > 0 && articles.TryGetValue(page.Url, out var old) && old.Modified == page.Modified) continue;
                            if (failures.TryGetValue(page.Url, out var failed) && failed.Modified == page.Modified
                                && (page.Modified.Length > 0 || failed.Attempted.AddDays(1) > now)) continue;
                            try
                            {
                                var html = await http.GetStringAsync(page.Url, ct);
                                articles[page.Url] = PatchNotesParser.Parse(page.Url, page.Modified, html);
                                failures.Remove(page.Url);
                            }
                            catch (InvalidDataException ex)
                            {
                                log.LogWarning(ex, "Skipping unreadable CCP patch page {Url}", page.Url);
                                failures[page.Url] = new(page.Modified, now);
                            }
                            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                            {
                                log.LogWarning(ex, "CCP patch page missing {Url}", page.Url);
                                missingPage = true;
                            }
                        }
                    }
                    foreach (var url in failures.Keys.Where(url => !seen.Contains(url)).ToArray())
                        failures.Remove(url);
                    if (articles.Count == 0 && failures.Count == 0 && !missingPage)
                        throw new InvalidDataException("No CCP patch articles found.");
                    if (missingPage || failures.Count > 0) _warning = CoverageWarning;
                    if (!missingPage) end = now;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
                    or OperationCanceledException or InvalidDataException or System.Xml.XmlException)
                {
                    log.LogWarning(ex, "CCP patch history refresh failed");
                    _warning = "Patch history refresh failed. Results cover cached articles only.";
                }
                _retry = end == DateTimeOffset.MinValue ? now.AddMinutes(10) : now;
                _cache = new(end, articles.Values.ToArray(), failures);
                if (articles.Count > 0 || failures.Count > 0)
                {
                    try { await SaveAsync(_cache, ct); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { log.LogWarning(ex, "Could not persist the patch history cache"); }
                }
            }
            return (_cache.Articles, _warning);
        }
        finally { _gate.Release(); }
    }

    private async Task SaveAsync(Snapshot snapshot, CancellationToken ct)
    {
        Directory.CreateDirectory(paths.Root);
        var temp = _path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            await using (var file = File.Create(temp))
                await JsonSerializer.SerializeAsync(file, snapshot, cancellationToken: ct);
            File.Move(temp, _path, true);
        }
        finally { File.Delete(temp); }
    }
}
