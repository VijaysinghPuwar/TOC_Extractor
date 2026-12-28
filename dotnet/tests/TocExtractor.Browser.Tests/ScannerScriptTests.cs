using System.Globalization;
using System.Text.Json;
using TocExtractor.Core.Politeness;

namespace TocExtractor.Browser.Tests;

/// <summary>
/// The scanner's page scripts, on pages shaped like the real sites that
/// broke them.
/// </summary>
[Trait("Category", "Browser")]
public sealed class ScannerScriptTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string FindChapters => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Scripts", "find-chapters.js"));

    private static string FindContent => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Scripts", "find-content.js"));

    private static Task<BrowserPageSource> StartAsync() =>
        BrowserPageSource.StartAsync(
            new UrlGuard(allowPrivateHosts: true),
            new BrowserPageSourceOptions { OperationBudget = TimeSpan.FromSeconds(20) },
            Token);

    private static string Row(int id, int n, string name) =>
        $"<tr class=\"chapter-row\"><td><a href=\"/fiction/7/a-book/chapter/{id}/{n}-{name}\">{n}. {name}</a></td></tr>";

    [Fact]
    public async Task The_numbered_MTL_index_wins_over_a_repeated_title_slug_and_teaser_without_opening_the_tab()
    {
        using var site = new LocalSite();
        site.Html("/novel/book/", """
            <button data-tab="chapters" onclick="document.querySelector('h1').textContent = 'Clicked'">Chapters</button>
            <h1>Original</h1><div class="i">2064<small>Chapters</small></div>
            <a href="chapter-1352-second/">Chapter 1352</a>
            <div hidden data-panel="chapters">
              <a class="ch-link" href="chapter-1352-first/"><strong>#1352</strong> First</a>
              <a class="ch-link" href="chapter-1353/"><strong>#1353</strong></a>
              <a class="ch-link" href="chapter-1354-next/"><strong>#1354</strong> Next</a>
              <a class="ch-link" href="chapter-1352-second/"><strong>#1355</strong> Chapter 1352: Second</a>
            </div>
            """);
        await using var source = await StartAsync();
        var (_, json) = await source.ProbeAsync(site.Url("/novel/book/"), FindChapters, TimeSpan.Zero, Token);
        using var result = JsonDocument.Parse(json);
        Assert.Equal("Original", result.RootElement.GetProperty("title").GetString());
        Assert.Equal(2064, result.RootElement.GetProperty("total").GetInt32());
        Assert.Equal([1352, 1353, 1354, 1355], Chapters(json).Select(c => c.Number).Order());
        Assert.EndsWith("chapter-1352-second/", Chapters(json).Single(c => c.Number == 1355).Url, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fanmtl_only_skips_the_tab_and_page_zero_when_the_list_is_present(bool populated)
    {
        using var site = new LocalSite();
        var row = populated ? "<a href='/novel/book_1.html'>Chapter 1</a>" : "";
        site.Html("/novel/book.html", $$"""
            <a class="_on" data-tab="chapters" href="?tab=chapters">Chapters</a>
            <section id="chapters" class="_on"><div id="chpagedlist">
              <ul class="pagination"><li class="active">1</li>
                <li><a data-ajax-update="#chpagedlist" href="/list?page=1&amp;wjm=book7">2</a></li></ul>
              <div class="chapter-list">{{row}}</div>
            </div></section>
            """);
        await using var source = await StartAsync();
        var (_, json) = await source.ProbeAsync(site.Url("/novel/book.html"), FindChapters, TimeSpan.Zero, Token);
        using var result = JsonDocument.Parse(json);
        Assert.Equal(populated ? 0 : 1, result.RootElement.GetProperty("lists").GetArrayLength());
        Assert.Equal(populated ? site.Url("/list?page=0&wjm=book7") : null, result.RootElement.GetProperty("firstPage").GetString());
        Assert.Equal(site.Url("/list?page=1&wjm=book7"), result.RootElement.GetProperty("pages")[0].GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("<select id='indexselect'><option>1</option><option>2</option></select>")]
    [InlineData("<script>const config = {totalPage: 2}</script>")]
    public async Task A_FreeWebNovel_picker_and_its_json_rows_only_supply_this_books_chapters(string picker)
    {
        using var site = new LocalSite();
        const string Path = "/novel/a-book";
        site.Html(Path, "<ul id='idData'><li><a href='/novel/a-book/chapter-1'>Chapter 1</a></li></ul>" + picker);
        const string Rows = """
            <a href="/novel/a-book/chapter-101">Chapter 101</a>
            <a href="/novel/a-book/chapter-101#top">Chapter 101</a>
            <a href="/novel/other/chapter-1">Chapter 1</a><a href="/novel/other/chapter-2">Chapter 2</a>
            <a href="https://other.invalid/novel/a-book/chapter-102">Chapter 102</a>
            <script>document.body.textContent='executed'</script>
            """;
        site.Html("/novel/a-book/", "<pre>" + System.Net.WebUtility.HtmlEncode(JsonSerializer.Serialize(new { code = 200, html = Rows })) + "</pre>");
        await using var source = await StartAsync();
        var (_, first) = await source.ProbeAsync(site.Url(Path), FindChapters, TimeSpan.Zero, Token);
        using var result = JsonDocument.Parse(first);
        Assert.Equal(2, result.RootElement.GetProperty("indexPages").GetInt32());
        Assert.Equal(1, Assert.Single(Chapters(first)).Number);
        var (_, last) = await source.ProbeAsync(site.Url(Path + "/?ajax=chapters&page=2"), FindChapters, TimeSpan.Zero, Token);
        Assert.Equal(site.Url(Path + "/chapter-101"), Assert.Single(Chapters(last)).Url);
    }

    [Fact]
    public async Task A_FreeWebNovel_chapter_uses_the_chapter_label_and_drops_inline_ad_slots()
    {
        using var site = new LocalSite();
        site.Html("/novel/a-book/chapter-101", """
            <h1>A Book</h1><span class="chapter">Chapter 101: Dawn</span>
            <div id="article">
              <p>They finished their breakfast together at the table in the garden.</p>
              <div id="bg-ssp-42">Ad slot one</div><div id="pf-42">Ad slot two</div>
              <p>Then they set out for the lake.</p>
            </div>
            """);
        await using var source = await StartAsync();
        var url = site.Url("/novel/a-book/chapter-101");
        var (_, json) = await source.ProbeAsync(url, FindContent, TimeSpan.Zero, Token);
        using var layout = JsonDocument.Parse(json);
        var chapter = await source.LoadChapterAsync(url, layout.RootElement.GetProperty("title").GetString()!,
            layout.RootElement.GetProperty("content").GetString()!, Token);
        Assert.Equal("Chapter 101: Dawn", chapter.Title);
        Assert.Contains("breakfast", chapter.Body, StringComparison.Ordinal);
        Assert.Contains("lake", chapter.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Ad slot", chapter.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("chapter-article-title", "chapter-content-refresh__body")]
    [InlineData("hdr-chapter", "chapter-text")]
    public async Task An_Omniportal_chapter_uses_the_story_instead_of_the_book_header(string title, string content)
    {
        using var site = new LocalSite();
        const string Path = "/omniportal/fq/7672035246438616089/7672035246438616091";
        site.Html(Path, $$"""
            <h1 class="novel-title">A Book</h1>
            <h1 class="{{title}}">Chapter 1: Outside</h1>
            <div class="{{content}}"><p>Sunlight reached the stone steps for the first time in months.</p></div>
            <nav><a href="/other">Discover more books</a></nav>
            """);
        await using var source = await StartAsync();
        var url = site.Url(Path);
        var (_, json) = await source.ProbeAsync(url, FindContent, TimeSpan.Zero, Token);
        using var layout = JsonDocument.Parse(json);
        var chapter = await source.LoadChapterAsync(url, layout.RootElement.GetProperty("title").GetString()!,
            layout.RootElement.GetProperty("content").GetString()!, Token);
        Assert.Equal("Chapter 1: Outside", chapter.Title);
        Assert.Equal("Sunlight reached the stone steps for the first time in months.", chapter.Body.Trim());
    }

    [Fact]
    public async Task Chapter_addresses_that_carry_an_id_are_numbered_by_title_not_by_id()
    {
        using var site = new LocalSite();
        site.Html("/fiction/7/a-book", "<h1>A Book</h1><table>"
            + Row(500100, 1, "arrival") + Row(500230, 2, "the-gate") + Row(500377, 3, "night")
            + "</table><a href=\"/fiction/9/other/chapter/800000/1-elsewhere\">1. Elsewhere</a>");

        await using var source = await StartAsync();
        var (_, json) = await source.ProbeAsync(site.Url("/fiction/7/a-book"), FindChapters, TimeSpan.FromSeconds(2), Token);

        var chapters = Chapters(json);
        Assert.Equal([1, 2, 3], chapters.Select(c => c.Number));
        Assert.All(chapters, c => Assert.Contains("/fiction/7/a-book/chapter/", c.Url, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Untitled_chapters_with_ids_are_numbered_by_their_place()
    {
        using var site = new LocalSite();
        site.Html("/fiction/7/a-book", """
            <h1>A Book</h1>
            <a href="/fiction/7/a-book/chapter/31/prologue">Prologue</a>
            <a href="/fiction/7/a-book/chapter/45/the-gate">The Gate</a>
            <a href="/fiction/7/a-book/chapter/52/night">Night</a>
            """);

        await using var source = await StartAsync();
        var (_, json) = await source.ProbeAsync(site.Url("/fiction/7/a-book"), FindChapters, TimeSpan.FromSeconds(2), Token);

        Assert.Equal(["Prologue", "The Gate", "Night"], Chapters(json).OrderBy(c => c.Number).Select(c => c.Title));
    }

    [Fact]
    public async Task A_list_the_page_pages_through_itself_is_read_whole_from_the_page_as_sent()
    {
        // All rows arrive with the page; its own script then keeps only the
        // first two and pages with buttons that have no address.
        var rows = string.Concat(Enumerable.Range(1, 6).Select(n => Row(500000 + n, n, "part")));
        using var site = new LocalSite();
        site.Html("/fiction/7/a-book", "<h1>A Book</h1><table id=\"list\">" + rows + "</table>"
            + "<ul class=\"pager\"><li><a>1</a></li><li><a>2</a></li><li><a>3</a></li></ul>"
            + "<script>[...document.querySelectorAll('#list tr')].slice(2).forEach(r => r.remove());</script>");

        await using var source = await StartAsync();
        var (_, json) = await source.ProbeAsync(site.Url("/fiction/7/a-book"), FindChapters, TimeSpan.FromSeconds(2), Token);

        Assert.Equal(Enumerable.Range(1, 6), Chapters(json).Select(c => c.Number).Order());
    }

    [Fact]
    public async Task A_chapter_list_behind_a_tab_is_opened_and_the_sites_count_is_read()
    {
        // Novellunar: "Synopsis | Chapters (1472)", the list loaded only
        // when the tab is pressed, fifty at a time.
        using var site = new LocalSite();
        site.Html("/novel/a-book", """
            <header><a href="/"><h1>Localhost</h1></a></header>
            <h1>A Book</h1>
            <a href="/novel/a-book/chapter/1">Read Now</a>
            <aside><a href="/novel/other/chapter/291">Chapter 291</a><a href="/novel/third/chapter/370">Chapter 370</a>
            <a href="/novel/fourth/chapter/12">Chapter 12</a></aside>
            <div><button id="syn">Synopsis</button><button id="tab">Chapters (1472)</button></div>
            <div id="body"><p>A synopsis.</p></div>
            <script>
              document.getElementById('tab').addEventListener('click', () => setTimeout(() => {
                let html = '';
                for (let n = 1; n <= 50; n++) html += `<a href="/novel/a-book/chapter/${n}">Chapter ${n} - Part</a>`;
                document.getElementById('body').innerHTML = html + '<button>1</button><button>2</button>';
              }, 600));
            </script>
            """);

        await using var source = await StartAsync();
        var (_, json) = await source.ProbeAsync(site.Url("/novel/a-book"), FindChapters, TimeSpan.FromSeconds(8), Token);

        Assert.Equal(Enumerable.Range(1, 50), Chapters(json).Select(c => c.Number).Order());
        Assert.Equal(1472, JsonDocument.Parse(json).RootElement.GetProperty("total").GetInt32());
        Assert.Equal("A Book", JsonDocument.Parse(json).RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Chapters_whose_titles_fall_behind_their_addresses_stay_in_the_book()
    {
        // novelfire: from "chapter-196" on, titles run behind the address
        // ("196 Chapter 195 Slug landing (Part 2)"); a later list page has
        // only such links, and it counted none of them.
        static string Link(int address, int titled) =>
            $"<li><a href=\"/book/a-book/chapter-{address}\"><span>{address}</span> Chapter {titled} Part</a></li>";
        var drifted = string.Concat(Enumerable.Range(201, 5).Select(n => Link(n, n - 3)));
        using var site = new LocalSite();
        site.Html("/book/a-book/chapters", "<h1>A Book</h1><ul>"
            + string.Concat(Enumerable.Range(194, 3).Select(n => Link(n, n))) + Link(197, 196) + Link(198, 196) + drifted
            + "</ul><a href=\"/book/other-book/chapter-9\">Chapter 9</a>");
        site.Html("/book/a-book/chapters-3", "<h1>A Book</h1><ul>" + drifted + "</ul>");

        await using var source = await StartAsync();
        var (_, json) = await source.ProbeAsync(site.Url("/book/a-book/chapters"), FindChapters, TimeSpan.FromSeconds(2), Token);
        var key = JsonDocument.Parse(json).RootElement.GetProperty("key").GetString()!;
        Assert.Equal([194, 195, 196, 197, 198, 201, 202, 203, 204, 205], Chapters(json).Select(c => int.Parse(c.Url[(c.Url.LastIndexOf('-') + 1)..], CultureInfo.InvariantCulture)).Order());

        var locked = "() => { window.__tocExtractorKey = " + JsonSerializer.Serialize(key) + "; return (" + FindChapters.Trim() + ")(); }";
        var (_, later) = await source.ProbeAsync(site.Url("/book/a-book/chapters-3"), locked, TimeSpan.FromSeconds(2), Token);
        Assert.Equal(5, Chapters(later).Count);
    }

    [Theory]
    [InlineData("""<div class="header-stats"><span><strong><i class="icon-book-open"></i> 938</strong><small>Chapters</small></span><span><strong>373.2K</strong><small>Views</small></span></div>""")]
    [InlineData("""<p>List of most recent chapters published for the A Book novel. A total of 938 chapters have been translated and the release date of the last chapter is Dec 1.</p>""")]
    public async Task The_count_novelfire_states_is_read(string stated)
    {
        using var site = new LocalSite();
        site.Html("/book/a-book", "<h1>A Book</h1>" + stated + "<a href=\"/book/a-book/chapter-1\">Chapter 1</a><a href=\"/book/a-book/chapter-2\">Chapter 2</a>");

        await using var source = await StartAsync();
        var (_, json) = await source.ProbeAsync(site.Url("/book/a-book"), FindChapters, TimeSpan.FromSeconds(2), Token);

        Assert.Equal(938, JsonDocument.Parse(json).RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task The_next_link_is_not_a_button_that_only_shares_its_style()
    {
        using var site = new LocalSite();
        site.Html("/fiction/7/a-book/chapter/2/two", """
            <header><a class="btn btn-primary adv-search" href="/search?advanced=true" aria-label="Advanced Search">?</a></header>
            <h1>2. Two</h1>
            <div class="row nav-buttons">
              <div class="col-xs-6"><a class="btn btn-primary" href="/fiction/7/a-book/chapter/1/one">Previous Chapter</a></div>
              <div class="col-xs-6"><a class="btn btn-primary" href="/fiction/7/a-book/chapter/3/three">Next Chapter</a></div>
            </div>
            <div class="chapter-inner"><p>The story, long enough to be the story of this chapter and nothing else on the page.</p>
            <p>More of the story, so the block with the most paragraph text is plainly this one.</p></div>
            <div class="row nav-buttons">
              <div class="col-xs-6"><a class="btn btn-primary" href="/fiction/7/a-book/chapter/1/one">Previous Chapter</a></div>
              <div class="col-xs-6"><a class="btn btn-primary" href="/fiction/7/a-book/chapter/3/three">Next Chapter</a></div>
            </div>
            """);

        await using var source = await StartAsync();
        var url = site.Url("/fiction/7/a-book/chapter/2/two");
        var (_, json) = await source.ProbeAsync(url, FindContent, TimeSpan.FromSeconds(2), Token);
        var next = JsonDocument.Parse(json).RootElement.GetProperty("next").GetString()!;

        var (_, followed) = await source.ProbeAsync(
            url, "() => document.querySelector(" + JsonSerializer.Serialize(next) + ").getAttribute('href')", TimeSpan.FromSeconds(1), Token);
        Assert.Equal("/fiction/7/a-book/chapter/3/three", followed);
    }

    private static List<(int Number, string Title, string Url)> Chapters(string json) =>
        [.. JsonDocument.Parse(json).RootElement.GetProperty("chapters").EnumerateArray()
            .Select(c => (c.GetProperty("number").GetInt32(), c.GetProperty("title").GetString()!, c.GetProperty("url").GetString()!))];
}
