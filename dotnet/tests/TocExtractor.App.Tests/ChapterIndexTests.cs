using System.Text.Json;
using TocExtractor.App.Scanning;
using TocExtractor.Core.Pages;
using TocExtractor.Core.Politeness;

namespace TocExtractor.App.Tests;

public sealed class ChapterIndexTests
{
    private const string Portal = "https://fictionzone.net/omniportal/fq/7672035246438616089";
    private const string Book = "https://freewebnovel.com/novel/shadow-slave";
    private const string One = """{"chapter_id":7672035246438616091,"chapter_number":"1","title":"First"}""";
    private const string Two = """{"chapter_id":"7672035246438616092","chapter_number":2,"status":"unlocked"}""";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Index(string entries, bool more = false) =>
        """{"data":{"chapters":[""" + entries + """],"pagination":{"has_more":""" + (more ? "true" : "false") + "}}}";

    private sealed class Site(params string[] replies) : IPageProbe
    {
        public List<string> Pages { get; } = [];

        public List<string> Requests { get; } = [];

        public int Status { get; init; } = 200;

        public bool Challenge { get; init; }

        public bool Repeat { get; init; }

        public Task<(int Status, string Json)> PostIndexAsync(string url, string json, CancellationToken cancellationToken)
        {
            Assert.Equal("https://fictionzone.net/api/__api_party/fictionzone", url);
            this.Requests.Add(json);
            return Task.FromResult((this.Status, replies[this.Requests.Count - 1]));
        }

        public Task<(string FinalUrl, string Json)> ProbeAsync(string url, string script, TimeSpan settle, CancellationToken cancellationToken = default)
        {
            this.Pages.Add(url);
            if (url == Portal)
            {
                return Task.FromResult((url, JsonSerializer.Serialize(new { title = "Portal", challenge = this.Challenge })));
            }

            if (url == Book || url.StartsWith(Book + "?", StringComparison.Ordinal))
            {
                var start = url == Book || this.Repeat ? 1 : 3;
                var list = new
                {
                    title = "Book",
                    indexPages = 2,
                    key = "book",
                    chapters = Enumerable.Range(start, 2).Select(n => new { number = n, title = $"Chapter {n}", url = $"{Book}/chapter-{n}", key = "book" }),
                };
                return Task.FromResult((url, JsonSerializer.Serialize(list)));
            }

            return Task.FromResult((url, """{"content":"div.chapter-text","contentChars":2000,"title":"h1"}"""));
        }
    }

    private static NovelScanner Scan(Site site, RobotsPolicy? rules = null) =>
        new(site, new UrlGuard(resolver: new PublicResolver()), rules ?? RobotsPolicy.Missing("https://fictionzone.net"), new RateLimiter(TimeSpan.Zero));

    [Fact]
    public async Task Omniportal_keeps_the_exact_ids_across_overlapping_pages_and_stops_before_locked_chapters()
    {
        const string Locked = """{"chapter_number":3,"status":"locked","chapter_id":"private"}""";
        var site = new Site(Index(Two + "," + One, true), Index(Two + "," + Locked));
        var result = await Scan(site).ScanAsync(Portal, Token);
        Assert.Null(result.Problem);
        Assert.True(result.Ready);
        Assert.Equal([Portal + "/7672035246438616091", Portal + "/7672035246438616092"], result.Chapters.Select(c => c.Url));
        Assert.Equal(2, site.Requests.Count);
        Assert.Equal(3, result.PagesRead);
        using var second = JsonDocument.Parse(site.Requests[1]);
        var query = second.RootElement.GetProperty("query");
        Assert.Equal("7672035246438616089", query.GetProperty("source_key").GetString());
        Assert.Equal("2", query.GetProperty("page").GetString());
        Assert.Contains(result.Notes, n => n.Contains("locked", StringComparison.Ordinal));
        Assert.DoesNotContain(site.Pages, p => p.Contains("private", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("\"unknown\"")]
    public async Task A_restricted_first_chapter_stops_before_opening_any_chapter(string vip)
    {
        var site = new Site(Index($$"""{"chapter_number":1,"chapter_id":"first","vip":{{vip}}}"""));
        var scan = await Scan(site).ScanAsync(Portal, Token);
        Assert.False(scan.Ready);
        Assert.Contains("locked", scan.Problem, StringComparison.Ordinal);
        Assert.Single(site.Pages);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"chapter_number":3,"chapter_id":"gap"}""")]
    [InlineData("""{"chapter_number":1,"chapter_id":"conflict"}""")]
    [InlineData("""{"chapter_number":2,"chapter_id":7672035246438616091}""")]
    [InlineData("""{"chapter_number":2,"chapter_id":"../wrong"}""")]
    [InlineData("""{"chapter_number":2,"chapter_id":true}""")]
    public async Task A_bad_row_never_gives_a_partial_book_or_an_untrusted_address(string entry)
    {
        var site = new Site(Index(One + "," + entry));
        var result = await Scan(site).ScanAsync(Portal, Token);
        Assert.False(result.Ready);
        Assert.Single(site.Pages);
    }

    [Fact]
    public async Task An_index_repeating_the_same_page_stops()
    {
        var site = new Site(Index(One, true), Index(One, true));
        Assert.False((await Scan(site).ScanAsync(Portal, Token)).Ready);
        Assert.Equal(2, site.Requests.Count);
    }

    [Theory]
    [InlineData(403, "refused")]
    [InlineData(429, "busy")]
    [InlineData(503, "busy")]
    [InlineData(200, "complete")]
    public async Task Index_failures_are_reported_without_probing_any_chapter(int status, string problem)
    {
        var site = new Site("<html>") { Status = status };
        var result = await Scan(site).ScanAsync(Portal, Token);
        Assert.Contains(problem, result.Problem, StringComparison.OrdinalIgnoreCase);
        Assert.Single(site.Pages);
    }

    [Fact]
    public async Task A_check_or_robots_refusal_prevents_even_the_first_index_request()
    {
        var check = new Site { Challenge = true };
        Assert.False((await Scan(check).ScanAsync(Portal, Token)).Ready);
        Assert.Empty(check.Requests);

        var site = new Site();
        var rules = RobotsPolicy.Parse("User-agent: *\nDisallow: /api/", "https://fictionzone.net");
        Assert.Equal(NovelScanner.RobotsRefused, (await Scan(site, rules).ScanAsync(Portal, Token)).Problem);
        Assert.Empty(site.Requests);
    }

    [Fact]
    public async Task Freewebnovel_reads_a_two_page_picker_once_each_including_its_last_page()
    {
        var site = new Site();
        var scan = await Scan(site).ScanAsync(Book, Token);
        Assert.Null(scan.Problem);
        Assert.Equal([1, 2, 3, 4], scan.Chapters.Select(c => c.Number));
        Assert.Equal([Book, Book + "?ajax=chapters&page=2", Book + "/chapter-3", Book + "/chapter-1"], site.Pages);
    }

    [Fact]
    public async Task A_picker_that_serves_page_one_again_is_not_reported_as_complete()
    {
        var site = new Site { Repeat = true };
        var scan = await Scan(site).ScanAsync(Book, Token);
        Assert.False(scan.Ready);
        Assert.Contains("page 2", scan.Problem, StringComparison.Ordinal);
    }
}
