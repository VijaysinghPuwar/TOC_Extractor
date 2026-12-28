using System.Reflection;
using System.Text.Json;
using TocExtractor.App.Session;
using TocExtractor.Core.Pages;
using TocExtractor.Core.Politeness;

namespace TocExtractor.App.Scanning;

/// <summary>
/// Works out, from nothing but a novel's page, where its chapters are and
/// where the story sits on a chapter page.
/// </summary>
/// <remarks>
/// <para>
/// The scan reads the page the way a person would: finds the list of
/// chapters, follows an "all chapters" page if there is one, and reads further
/// list pages while they keep adding chapters. Then it opens the first
/// chapter, finds the story, title and next/previous links, and checks those
/// on a second chapter, so a selector that only happened to fit one page is
/// caught before a download relies on it.
/// </para>
/// <para>
/// Every page it reads goes through the same rules as a download: the URL
/// guard, robots.txt, and the per-host delay. A list page robots.txt closes
/// is not read, and the scan says so, because the download can often reach
/// those chapters another way (walking next or previous links).
/// </para>
/// </remarks>
public sealed partial class NovelScanner(
    IPageProbe probe,
    UrlGuard guard,
    RobotsPolicy robots,
    RateLimiter limiter,
    bool sessionAuthenticated = false,
    Action<string>? log = null,
    Func<HumanCheckException, CancellationToken, Task<bool>>? onHumanCheck = null)
{
    /// <summary>A ceiling on list pages read, against a site whose pages never end.</summary>
    public const int MaxListPages = 300;

    /// <summary>List pages in a row that add nothing before paging stops.</summary>
    private const int UnproductiveLimit = 2;

    /// <summary>Times the person is asked to pass a check before the scan says it will not pass.</summary>
    private const int CheckRounds = 3;

    internal const string RobotsRefused =
        "This site's robots.txt does not allow tools like this app to read its pages, so this book cannot be saved from here. "
        + "If you have an account on the site, press Sign in and sign in first: a signed-in reader's pages can be read.";

    internal const string CheckWontPass =
        "The site's security check did not let this browser through. Wait a few minutes and scan again. "
        + "If it keeps happening, the site blocks tools like this app.";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly string FindChapters = Script("find-chapters.js");
    private static readonly string FindContent = Script("find-content.js");

    /// <summary>Tries at a page that fails to load for a reason that passes (a reset or a timeout).</summary>
    internal const int LoadAttempts = 3;

    private readonly HashSet<string> visited = new(StringComparer.Ordinal);
    private readonly List<string> notes = [];
    private Func<TimeSpan, CancellationToken, Task> delay = Task.Delay;

    /// <summary>How the scan waits before trying a page again; replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay
    {
        get => this.delay;
        init => this.delay = value;
    }

    /// <summary>Where the novel page sent the scan when it lives on another site, or null.</summary>
    public string? MovedTo { get; private set; }

    /// <summary>The page reached, when it is on another site than the one asked for ("www." aside).</summary>
    internal static string? MovedSite(string asked, string reached)
    {
        if (!Uri.TryCreate(asked, UriKind.Absolute, out var from) || !Uri.TryCreate(reached, UriKind.Absolute, out var to)
            || to.Scheme is not ("http" or "https"))
        {
            return null;
        }

        static string Bare(Uri uri) => uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        return string.Equals(Bare(from), Bare(to), StringComparison.OrdinalIgnoreCase) ? null : to.AbsoluteUri;
    }

    /// <summary>A failure that trying again can get past: a timeout, or a dropped or refused connection.</summary>
    internal static bool IsTransient(PageException failure) =>
        failure is PageTimeoutException
        || (failure.GetType() == typeof(PageException)
            && !failure.Message.Contains("browser was closed", StringComparison.OrdinalIgnoreCase)
            && !failure.Message.Contains("has been closed", StringComparison.OrdinalIgnoreCase)
            && !failure.Message.Contains("not started", StringComparison.OrdinalIgnoreCase));

    /// <summary>A few seconds, then longer: long enough for a dropped connection to come back.</summary>
    internal static TimeSpan TransientWait(int attempt) => TimeSpan.FromSeconds(attempt == 1 ? 3 : 8);

    /// <summary>Longer for a site that said it is busy: it asked for less, and a quick knock is another one counted.</summary>
    internal static TimeSpan BusyWait(int attempt) => PageException.BusyWait(attempt);

    /// <summary>
    /// Tries for a page the site keeps saying it is busy for: more than for a
    /// dropped connection. Three tries, 26 seconds, was not enough: on 2.6.10
    /// novelfire refused a novel page that long four times in two weeks, while
    /// other books saved from it, and the scan ended "could not be read". A
    /// saved chapter is tried five times over about a minute and none was lost.
    /// </summary>
    internal const int BusyAttempts = 5;

    private static int AttemptsFor(PageException failure) => IsBusy(failure) ? BusyAttempts : LoadAttempts;

    /// <summary>The site answered "too many requests" or a server error (HTTP 429, 5xx).</summary>
    internal static bool IsBusy(PageException failure) => failure.IsSiteBusy;

    internal static string SiteBusy(int chapter) => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"The site is busy and asked this app to slow down (it answered \"too many requests\"), so the scan could not open chapter {chapter}. ")
        + "Wait a few minutes and scan again, and scan one book from this site at a time.";

    internal const string NovelPageBusy =
        "The site is busy and asked this app to slow down (it answered \"too many requests\" for about two minutes), so the scan could not open the novel page. "
        + "Wait a few minutes and scan again. Books already saving from this site carry on.";

    // Whether the last chapter page the scan opened failed because the site was busy.
    private bool lastBusy;

    // Whether the last list page the scan read failed because the site was busy.
    private bool listBusy;

    // Keyed by address, not number: a site can give two chapters one number.
    private readonly Dictionary<string, ChapterLink> links = new(StringComparer.Ordinal);
    private string? locked;
    private bool checkFailed;
    private bool robotsRefused;

    // The site's own count of the book's chapters, when a list page gives it.
    private int? total;

    // Where the book's first chapter is, when known.
    private string? firstUrl;

    // Chapter numbers are places in the whole book (see ScanResult.PositionalNumbers).
    private bool positional;
    private List<ScannedChapter> chapters = [];

    // Numbers the site's titles skip with no page between (see Order).
    private readonly HashSet<int> skipped = [];

    /// <summary>The most numbers one title is taken to skip: a slip of a few, not a missing stretch.</summary>
    internal const int MostSkipped = 3;

    public async Task<ScanResult> ScanAsync(string novelUrl, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(novelUrl);

        var first = await this.ReadListAsync(novelUrl, cancellationToken).ConfigureAwait(false);
        if (first is null)
        {
            return this.checkFailed
                ? this.Result(novelUrl, "", CheckWontPass, Obstacle.HumanCheck)
                : this.robotsRefused
                    ? this.Result(novelUrl, "", RobotsRefused)
                    : this.listBusy
                        ? this.Result(novelUrl, "", NovelPageBusy)
                        : this.Result(novelUrl, "", problem: "The novel page could not be read. See the activity log for why.");
        }

        // pandanovel.co answers every book page with a redirect to the same
        // book on novelfire.net. The page then shows under the address asked
        // for while every link on it is to the other site, so only one
        // chapter of 68 was found. The book is that site's: the session
        // scans it there, with that site's robots.txt and pace.
        if (MovedSite(novelUrl, first.FinalUrl) is { } moved)
        {
            this.MovedTo = moved;
            return this.Result(novelUrl, first.Probe.Title, $"This book is on {new Uri(moved).Host}: {moved}");
        }

        if (first.Probe.Challenge || first.Probe.SignIn)
        {
            var obstacle = first.Probe.Challenge ? Obstacle.HumanCheck : Obstacle.SignIn;
            return this.Result(novelUrl, first.Probe.Title, PageCheck.Advice(obstacle), obstacle);
        }

        var title = first.Probe.Title;
        if (OmniportalBook(first.FinalUrl) is { } book)
        {
            var problem = await this.ReadOmniportalAsync(book, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
            {
                return this.Result(novelUrl, title, problem);
            }

            return await this.CheckLayoutAsync(novelUrl, title, cancellationToken).ConfigureAwait(false);
        }

        List<ListPage> read = [first];

        // An "all chapters" page, when the novel page shows only some.
        foreach (var list in first.Probe.Lists
                     .DistinctBy(l => Normalise(l.Url), StringComparer.Ordinal)
                     .Where(l => !this.visited.Contains(Normalise(l.Url)))
                     .OrderByDescending(l => l.Text.Contains("chapter", StringComparison.OrdinalIgnoreCase) || l.Url.Contains("chapter", StringComparison.OrdinalIgnoreCase))
                     .Take(2))
        {
            var page = await this.ReadListAsync(list.Url, cancellationToken).ConfigureAwait(false);
            if (page is not null)
            {
                read.Add(page);
                this.notes.Add($"Read the chapter list at {list.Url}.");
            }
        }

        // Lock onto this book's chapter addresses: the pattern of the page
        // that listed the most. From here on, only links following it count.
        this.locked = read.Select(page => page.Probe)
            .Where(probe => probe.Key is not null)
            .OrderByDescending(probe => probe.Chapters.Count)
            .Select(probe => probe.Key)
            .FirstOrDefault();
        foreach (var page in read)
        {
            this.Merge(page.Probe);
        }

        if (first.Probe.IndexPages is { } pages && IsFreeWebNovel(first.FinalUrl))
        {
            if (await this.ReadChapterPickerAsync(first.FinalUrl, pages, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                return this.Result(novelUrl, title, problem, this.checkFailed ? Obstacle.HumanCheck : Obstacle.None);
            }
        }
        else
        {
            await this.ReadListPagesAsync(read, cancellationToken).ConfigureAwait(false);
        }

        await this.ReadFirstChapterAsync(read, cancellationToken).ConfigureAwait(false);
        this.chapters = this.Order();
        this.ExtendToTotal();

        if (this.chapters.Count == 0)
        {
            return this.Result(
                novelUrl,
                title,
                "No chapter list was found on this page. Open the page that lists the chapters and scan that instead.");
        }

        return await this.CheckLayoutAsync(novelUrl, title, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ScanResult> CheckLayoutAsync(string novelUrl, string title, CancellationToken cancellationToken)
    {
        var layout = await this.FindLayoutAsync(cancellationToken).ConfigureAwait(false);
        return layout.Layout is null
            ? this.checkFailed
                ? this.Result(novelUrl, title, CheckWontPass, Obstacle.HumanCheck)
                : this.Result(novelUrl, title, layout.Problem)
            : this.Result(novelUrl, title, problem: null) with { Layout = layout.Layout };
    }

    /// <summary>Probe a page, once more if it is slow; if the site asks for a person, wait for them and try once more.</summary>
    private async Task<(string FinalUrl, string Json)> ProbeOnceMoreAfterCheckAsync(
        string url, string script, TimeSpan settle, CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await probe.ProbeAsync(url, script, settle, cancellationToken).ConfigureAwait(false);
                }
                catch (PageException failed) when (attempt < AttemptsFor(failed) && IsTransient(failed))
                {
                    // A chapter that fails to load is tried again, and the
                    // novel page and list pages deserve the same: in a 25-book
                    // run a site took 30 seconds once, and on a connection that
                    // drops now and then ("read ECONNRESET", "connect
                    // ETIMEDOUT") one reset lost the whole book, or left a
                    // 2,443-chapter book listing 601.
                    var wait = IsBusy(failed) ? BusyWait(attempt) : TransientWait(attempt);
                    log?.Invoke($"scan: could not read {url} ({failed.Message.Split('\n')[0].Trim()}); trying again in {wait.TotalSeconds:0}s");
                    await this.delay(wait, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (HumanCheckException first) when (onHumanCheck is not null)
        {
            var check = first;
            for (var round = 1; ; round++)
            {
                log?.Invoke($"scan: {url} asked to check you are human; waiting for you in the browser");
                if (!await onHumanCheck(check, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }

                try
                {
                    return await probe.ProbeAsync(url, script, settle, cancellationToken).ConfigureAwait(false);
                }
                catch (HumanCheckException again) when (round < CheckRounds)
                {
                    check = again;
                }
            }
        }
    }

    internal static string Script(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"missing embedded script {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Normalise(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Query) : url;

    private static bool IsFreeWebNovel(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host is "freewebnovel.com" or "www.freewebnovel.com"
        && uri.AbsolutePath.Trim('/').Split('/') is ["novel", _];

    private async Task<string?> ReadChapterPickerAsync(string url, int pages, CancellationToken token)
    {
        var book = new Uri(url).GetLeftPart(UriPartial.Path);
        var seen = new HashSet<string>(StringComparer.Ordinal) { string.Join('\n', this.links.Keys.Order(StringComparer.Ordinal)) };
        // The visible list is page one. Use the normal guarded navigation
        // for each fragment, including pacing, busy responses and checks.
        for (var page = this.links.Count == 0 ? 1 : 2; page <= pages; page++)
        {
            if (page > MaxListPages)
            {
                return "The chapter list exceeds the scan limit. Choose a smaller list.";
            }

            var address = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{book}?ajax=chapters&page={page}");
            var result = await this.ReadListAsync(address, token).ConfigureAwait(false);
            if (result is null || result.FinalUrl != address || result.Probe.Chapters.Count == 0 || result.Probe.Key is null
                || (this.locked is not null && this.locked != result.Probe.Key)
                || !seen.Add(string.Join('\n', result.Probe.Chapters.Select(c => c.Url).Order(StringComparer.Ordinal))))
            {
                return this.checkFailed ? CheckWontPass : this.robotsRefused ? RobotsRefused : this.listBusy ? NovelPageBusy
                    : $"Could not read chapter list page {page} of {pages}. Scan again to get the whole list.";
            }

            if (this.locked is null)
            {
                this.locked = result.Probe.Key;
                this.Merge(result.Probe);
            }

            pages = Math.Max(pages, result.Probe.IndexPages ?? 0);
        }

        return null;
    }

    /// <summary>Read further numbered list pages, pattern by pattern, while they keep adding chapters.</summary>
    private async Task ReadListPagesAsync(List<ListPage> read, CancellationToken cancellationToken)
    {
        var firstPages = read.Select(page => page.Probe.FirstPage).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var patterns = read
            .SelectMany(page => page.Probe.Pages)
            .GroupBy(p => p.Pattern, StringComparer.Ordinal)
            .Where(g => g.Select(p => p.Url).Distinct(StringComparer.Ordinal).Count() >= 2
                || g.Any(p => !p.Text.All(char.IsDigit)))
            .OrderByDescending(g => g.Count())
            .Take(3)
            .Select(g => g.Key)
            .ToList();

        var budget = MaxListPages;
        foreach (var pattern in patterns)
        {
            // Always the lowest page number next. A pager shows only pages
            // near the one open ("1 2 3 4 5 6 ... 14 15"), so pages 7-13
            // appear only on later pages: read in the order found, page 15
            // came before them, then "?page=1" again added nothing and ended
            // paging, and novelfire's list stopped at 772 of 1,472 chapters.
            List<string> queue = [.. read
                .SelectMany(page => page.Probe.Pages)
                .Where(p => p.Pattern == pattern)
                .Select(p => p.Url)
                .Distinct(StringComparer.Ordinal)];
            var unproductive = 0;
            var any = false;
            while (queue.Count > 0 && budget > 0 && unproductive < UnproductiveLimit)
            {
                var url = queue.MinBy(PageNumber)!;
                queue.Remove(url);
                if (firstPages.Contains(url) || this.visited.Contains(Normalise(url)))
                {
                    continue;
                }

                if (!this.Permitted(url, out var reason))
                {
                    this.notes.Add($"Did not read list pages like {url}: {reason}. Chapters they would list can still be reached from neighbouring chapters.");
                    break;
                }

                budget--;
                var before = this.links.Count;
                var page = await this.ReadListAsync(url, cancellationToken).ConfigureAwait(false);
                if (page is null)
                {
                    unproductive++;
                    continue;
                }

                any = true;

                // A page that loaded and added nothing ends paging: the next
                // would not either, and on a site that counts visits every
                // wasted page brings its check closer. A page that failed to
                // load is only one strike, and so is a page that repeats an
                // earlier one ("?page=1" after the list itself) while later
                // pages are still waiting.
                foreach (var more in page.Probe.Pages.Where(p => p.Pattern == pattern))
                {
                    if (!this.visited.Contains(Normalise(more.Url)) && !queue.Contains(more.Url))
                    {
                        queue.Add(more.Url);
                    }
                }

                unproductive = this.links.Count > before ? 0
                    : queue.Any(next => PageNumber(next) > PageNumber(url) && PageNumber(next) != int.MaxValue) ? unproductive + 1
                    : UnproductiveLimit;
            }

            if (any)
            {
                this.notes.Add($"Read {MaxListPages - budget} list page(s).");
            }
        }
    }

    private static int PageNumber(string url)
    {
        // FanMTL puts the book slug (which can contain digits) after ?page=.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && int.TryParse(System.Web.HttpUtility.ParseQueryString(uri.Query)["page"],
                System.Globalization.CultureInfo.InvariantCulture, out var page))
        {
            return page;
        }

        var digits = new string([.. url.Reverse().SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).Reverse()]);
        return int.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
    }

    private const string RobotsReason = "robots.txt disallows them";

    private bool Permitted(string url, out string reason)
    {
        var verdict = guard.Check(url);
        if (!verdict.Allowed)
        {
            reason = "the address is not allowed";
            return false;
        }

        if (!robots.CanFetch(url) && !sessionAuthenticated)
        {
            reason = RobotsReason;
            return false;
        }

        reason = "";
        return true;
    }

    private async Task<ListPage?> ReadListAsync(string url, CancellationToken cancellationToken)
    {
        this.visited.Add(Normalise(url));

        // A check that did not pass will not pass on the next page either;
        // asking again only shows the person another one.
        if (this.checkFailed)
        {
            return null;
        }

        if (!this.Permitted(url, out var reason))
        {
            this.robotsRefused |= reason == RobotsReason;
            log?.Invoke($"scan: skipped {url}: {reason}");
            this.notes.Add($"Did not read {url}: {reason}.");
            return null;
        }

        try
        {
            await limiter.AcquireAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
            var script = this.locked is null
                ? FindChapters
                : "() => { window.__tocExtractorKey = " + JsonSerializer.Serialize(this.locked) + "; return (" + FindChapters.Trim() + ")(); }";
            var (finalUrl, json) = await this.ProbeOnceMoreAfterCheckAsync(url, script, TimeSpan.FromSeconds(8), cancellationToken)
                .ConfigureAwait(false);
            this.visited.Add(Normalise(finalUrl));
            var found = JsonSerializer.Deserialize<ListProbe>(json, Json) ?? new ListProbe();
            var added = this.locked is null ? 0 : this.Merge(found);
            log?.Invoke($"scan: read {url}: {found.Chapters.Count} chapter link(s)"
                + (this.locked is null ? "" : $", {added} new"));
            return new ListPage(url, found, finalUrl);
        }
        catch (HumanCheckException)
        {
            log?.Invoke($"scan: the check on {url} did not pass");
            this.notes.Add($"The security check on {url} did not pass.");
            this.checkFailed = true;
            return null;
        }
        catch (PageException exception)
        {
            log?.Invoke($"scan: could not read {url}: {exception.Message}");
            this.notes.Add($"Could not read {url}: {exception.Message}");
            this.listBusy = IsBusy(exception);
            return null;
        }
    }

    /// <summary>Add a page's chapter links that follow this book's pattern. Returns how many were new.</summary>
    private int Merge(ListProbe found)
    {
        if (found.Total is { } said and > 0 and < 1_000_000)
        {
            this.total = Math.Max(this.total ?? 0, said);
        }

        var added = 0;
        foreach (var chapter in found.Chapters)
        {
            if (chapter.Number > 0 && (this.locked is null || chapter.Key == this.locked)
                && this.links.TryAdd(chapter.Url, chapter))
            {
                added++;
            }
        }

        return added;
    }

    /// <summary>
    /// Follow a "Start reading" or "First chapter" link when chapter 1 is not
    /// listed: newest-first lists often never show it, and it is the anchor
    /// every early range is reached from.
    /// </summary>
    private async Task ReadFirstChapterAsync(List<ListPage> read, CancellationToken cancellationToken)
    {
        if (HasTrueChapterOne(this.links.Values))
        {
            this.firstUrl = this.links.Values.Where(link => link.Number == 1)
                .OrderBy(link => TrailingId(link.Url) ?? long.MaxValue).First().Url;
            return;
        }

        var first = read.SelectMany(page => page.Probe.Firsts).Select(link => link.Url).FirstOrDefault();
        if (first is null)
        {
            return;
        }

        var found = await this.ProbeContentAsync(first, FindContent, cancellationToken, keepUrl: true).ConfigureAwait(false);
        var landed = found?.Canonical is { } canonical && Uri.TryCreate(canonical, UriKind.Absolute, out _)
            ? canonical
            : found?.FinalUrl;
        if (landed is { } url && (ChapterNumbers.FromTitle(found!.TitleText) ?? 1) == 1)
        {
            this.links.TryAdd(url, new ChapterLink(url, 1, found.TitleText ?? "Chapter 1", this.locked));
            this.firstUrl = url;
            this.notes.Add("Found chapter 1 through the site's first-chapter link.");
        }
    }

    /// <summary>
    /// Whether the chapters found include the book's real first chapter.
    /// </summary>
    /// <remarks>
    /// A chapter labelled 1 is not enough: a book in several parts has a
    /// "Book 2: Chapter 1" that a newest-first list shows while the real
    /// first chapter is pages back. When the addresses carry ids, the one
    /// labelled 1 must also come first; otherwise the site's first-chapter
    /// link is followed.
    /// </remarks>
    internal static bool HasTrueChapterOne(IEnumerable<ChapterLink> found)
    {
        var all = found.ToList();
        var ones = all.Where(link => link.Number == 1).ToList();
        if (ones.Count == 0)
        {
            return false;
        }

        var ids = all.Select(link => TrailingId(link.Url)).ToList();
        if (ids.Any(id => id is null))
        {
            return true;
        }

        var earliest = ids.Min();
        return ones.Any(one => TrailingId(one.Url) == earliest);
    }

    /// <summary>
    /// Put the chapters in reading order and give each a number.
    /// </summary>
    /// <remarks>
    /// Titles are not always right: a site can label two chapters with one
    /// number, or skip one. When every address ends in an id and the ids agree
    /// with the titles for nearly every neighbour, the ids are the reading
    /// order, and a chapter whose label goes backwards is numbered by its
    /// place instead. Otherwise the titles are the order and the first of
    /// two same-numbered chapters is kept.
    /// </remarks>
    private List<ScannedChapter> Order()
    {
        var all = this.links.Values.ToList();
        if (this.ByPlace(all) is { } placed)
        {
            return placed;
        }

        var ids = all.Select(link => TrailingId(link.Url)).ToList();
        if (all.Count >= 3 && ids.All(id => id is not null) && ids.Distinct().Count() == ids.Count)
        {
            var byId = all.Zip(ids, (link, id) => (link, id: id!.Value)).OrderBy(pair => pair.id).Select(pair => pair.link).ToList();
            var agreeing = byId.Zip(byId.Skip(1), (a, b) => b.Number > a.Number).Count(ok => ok);
            if (agreeing >= 0.9 * (byId.Count - 1))
            {
                List<ScannedChapter> ordered = [];
                List<string> renumbered = [];
                List<string> skipped = [];
                var previous = 0;
                long? previousId = null;
                foreach (var (link, id) in byId.Select(link => (link, TrailingId(link.Url)!.Value)))
                {
                    var number = link.Number > previous ? link.Number : previous + 1;
                    if (number != link.Number)
                    {
                        renumbered.Add($"\"{Short(link.Title)}\" is numbered {number} by its place (the site says {link.Number})");
                    }

                    // A title a few ahead of the chapter before it, at the very
                    // next address: the site skipped a number, and no page lies
                    // between. novelfire's "chapter-283" is "Chapter 284" right
                    // after "chapter-282"; 283 was planned as a gap, reached by
                    // following links, never found, and every Save after said
                    // "Not saved: 283" and left the book file stopping at 282.
                    if (previous > 0 && number > previous + 1 && number - previous - 1 <= MostSkipped && previousId + 1 == id)
                    {
                        for (var n = previous + 1; n < number; n++)
                        {
                            this.skipped.Add(n);
                        }

                        skipped.Add($"\"{Short(link.Title)}\" comes right after chapter {previous}");
                    }

                    ordered.Add(new ScannedChapter(number, link.Title, link.Url));
                    previous = number;
                    previousId = id;
                }

                if (skipped.Count > 0)
                {
                    this.notes.Add(string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"The site's titles skip chapter(s) {Pipeline.BookFiles.Ranges([.. this.skipped.Order()])}: ")
                        + string.Join("; ", skipped.Take(3)) + (skipped.Count > 3 ? "; and more" : "")
                        + ". No page is missing there, so those numbers are left out of the book.");
                }

                if (renumbered.Count > 0)
                {
                    // A book whose titles fall behind for good (novelfire's
                    // split chapters) renumbers hundreds: name a few.
                    var shown = string.Join("; ", renumbered.Take(3))
                        + (renumbered.Count > 3 ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"; and {renumbered.Count - 3:N0} more") : "");
                    this.notes.Add("Some chapters repeat an earlier number on the site: " + shown + ".");
                }

                return ordered;
            }
        }

        return [.. all.GroupBy(link => link.Number).Select(group => group.First()).OrderBy(link => link.Number)
            .Select(link => new ScannedChapter(link.Number, link.Title, link.Url))];
    }

    /// <summary>
    /// Reach the site's own count of chapters when its list shows only the
    /// first of them: novellunar lists fifty at a time behind buttons with no
    /// address, and says "Chapters (1472)". When every listed address follows
    /// the chapter number, the newest is added by its address, and the range
    /// planner builds (and checks) the ones between.
    /// </summary>
    private void ExtendToTotal()
    {
        if (this.positional || this.total is not { } count || count > 100_000 || this.chapters.Count == 0
            || count <= this.chapters[^1].Number || this.chapters.Count >= 0.9 * count)
        {
            return;
        }

        // Never a short book in silence: a list that stopped early (a 938-
        // chapter book once scanned as 195) says so, even when the rest
        // cannot be reached by address.
        if (AddressPattern.Find(this.chapters) is not { } pattern)
        {
            this.notes.Add(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"The site counts {count:N0} chapters, but the scan found {this.chapters.Count:N0}, so some are missing from this scan. Scan again, or scan the site's chapter list page."));
            return;
        }

        var listed = this.chapters.Count;
        var newest = pattern.For(count);
        this.chapters.Add(new ScannedChapter(count, $"Chapter {count}", newest));
        this.notes.Add(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"The site counts {count:N0} chapters and its list shows {listed:N0}; the others are opened by their address, like {newest}."));
    }

    /// <summary>A title numbered within a part:"Arc 9: Chapter 38", "Book 2: Chapter 1", "1.2: Red Rain".</summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"\b(?:arc|book|volume|vol\.?|part|season|act|saga)\s*[#:.\-]?\s*\d+\b.*?\b(?:chapter|chap|ch\.?|episode|ep\.?)\s*[#:.\-]?\s*\d+|^\s*\d+\.\d+\s*[:\-–]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex PartScopedTitle();

    /// <summary>
    /// Whether a book restarts its chapter numbers in each part, so the
    /// numbers in its titles are not places in the book.
    /// </summary>
    /// <remarks>
    /// Two things together, so a book merely labelled "Volume 1 Chapter 5"
    /// with numbers running through the whole book is left alone: most titles
    /// name a part and a chapter, and the site says the book has more
    /// chapters than any title's number reaches.
    /// </remarks>
    internal static bool RestartsNumbering(IReadOnlyCollection<ChapterLink> found, int? total)
    {
        if (total is not { } count || found.Count < 3)
        {
            return false;
        }

        var scoped = found.Count(link => PartScopedTitle().IsMatch(link.Title));
        return scoped >= 0.5 * found.Count && count > found.Max(link => link.Number);
    }

    /// <summary>
    /// Number the chapters by their place in the whole book, for a book that
    /// restarts its numbering in each part. Chapter 1 is where the site's
    /// first-chapter link leads; the newest listed chapter is the site's own
    /// total, and the others count down from it in address order. Null when
    /// that does not apply.
    /// </summary>
    private List<ScannedChapter>? ByPlace(List<ChapterLink> all)
    {
        if (!RestartsNumbering(all, this.total) || this.total is not { } count)
        {
            return null;
        }

        var listed = all.Where(link => link.Url != this.firstUrl).ToList();
        var ids = listed.Select(link => TrailingId(link.Url)).ToList();
        if (ids.Any(id => id is null) || ids.Distinct().Count() != ids.Count)
        {
            this.notes.Add("This book restarts its chapter numbers in each part, and its chapter addresses do not show their order, so only chapter 1 can be placed for sure.");
            this.positional = true;
            return this.firstUrl is { } only ? [new ScannedChapter(1, all.First(link => link.Url == only).Title, only)] : [];
        }

        // Newest first: the highest address is the site's last chapter.
        var newestFirst = listed.Zip(ids, (link, id) => (link, id: id!.Value)).OrderByDescending(pair => pair.id).ToList();
        List<ScannedChapter> ordered = [];
        for (var i = 0; i < newestFirst.Count; i++)
        {
            var place = count - i;
            if (place <= 1)
            {
                break;
            }

            ordered.Add(new ScannedChapter(place, newestFirst[i].link.Title, newestFirst[i].link.Url));
        }

        if (this.firstUrl is { } first)
        {
            ordered.Add(new ScannedChapter(1, all.First(link => link.Url == first).Title, first));
        }

        ordered.Reverse();
        this.positional = true;
        this.notes.Add(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"This book restarts its chapter numbers in each part (\"{Short(newestFirst[0].link.Title)}\"), so chapters are numbered by their place in the whole book instead: the site counts {count:N0} chapters, and the newest is chapter {count:N0}."));
        return ordered;
    }

    private static string Short(string title) => title.Length <= 50 ? title : title[..50] + "...";

    internal static long? TrailingId(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        var end = path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? path.Length - 5
            : path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) ? path.Length - 4 : path.Length;
        var start = end;
        while (start > 0 && char.IsDigit(path[start - 1]))
        {
            start--;
        }

        return end - start is > 0 and <= 12 && long.TryParse(path.AsSpan(start, end - start), System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
    }

    /// <summary>Find the chapter page's parts on one chapter, and confirm them on another.</summary>
    private async Task<(ChapterLayout? Layout, string Problem)> FindLayoutAsync(CancellationToken cancellationToken)
    {
        // Found on a middle chapter, which has both a next and a previous
        // link, and confirmed on the first, whose previous link goes nowhere.
        var ordered = this.chapters;
        var sample = ordered[ordered.Count / 2];
        var check = ordered.Count > 1 ? ordered[0] : null;

        // Chapter pages robots.txt refuses: say so, rather than "could not
        // find the story text", which sent people looking for a site problem.
        if (!this.Permitted(sample.Url, out var refused) && refused == RobotsReason)
        {
            this.notes.Add($"Could not open chapter page {sample.Url}: {refused}.");
            return (null, RobotsRefused);
        }

        // One more try before giving up: a single slow or interrupted page
        // load must not decide the whole scan.
        var found = await this.ProbeContentAsync(sample.Url, FindContent, cancellationToken).ConfigureAwait(false);
        // Not after a busy answer: that page was already tried five times
        // over two minutes, and five more only keep the site busier.
        if ((found is null || found.Content is null || found.ContentChars < 200) && !this.lastBusy)
        {
            log?.Invoke($"scan: chapter {sample.Number} did not show its story; trying once more");
            found = await this.ProbeContentAsync(sample.Url, FindContent, cancellationToken).ConfigureAwait(false);
        }

        if (found is null && this.lastBusy)
        {
            // Not "may not be supported": the site is supported, and only
            // asked for fewer pages.
            this.notes.Add($"Could not open chapter page {sample.Url}: the site was busy.");
            return (null, SiteBusy(sample.Number));
        }

        if (found is null || found.Content is null || found.ContentChars < 200)
        {
            return (null, $"Could not find the story text on chapter {sample.Number}. This site may not be supported yet; Details shows what was tried.");
        }

        if (found.Challenge)
        {
            return (null, PageCheck.Advice(Obstacle.HumanCheck));
        }

        if (found.Locked && !sessionAuthenticated)
        {
            return (null, "Sign in required. This site shows only part of each chapter unless you're signed in. "
                + "Press Sign in, sign in in the browser window, then press Done and scan again.");
        }

        if (check is not null)
        {
            var confirm = await this.ProbeContentAsync(check.Url, Confirm(found), cancellationToken).ConfigureAwait(false);
            if (confirm is null || confirm.ContentChars < 200)
            {
                return (null, $"The story text was found on chapter {sample.Number} but not on chapter {check.Number}, so the pages differ too much to save safely.");
            }
        }

        this.notes.Add($"Story text is in {found.Content}, the title in {found.Title ?? "the page title"}.");
        return (new ChapterLayout(found.Title ?? "title", found.Content, found.Next, found.Prev), "");
    }

    /// <summary>A script that measures the found selectors on another chapter.</summary>
    private static string Confirm(ContentProbe found) =>
        "() => { const el = document.querySelector(" + JsonSerializer.Serialize(found.Content) + ");"
        + " return JSON.stringify({ content: " + JsonSerializer.Serialize(found.Content)
        + ", contentChars: el ? (el.innerText || '').trim().length : 0 }); }";

    private async Task<ContentProbe?> ProbeContentAsync(
        string url, string script, CancellationToken cancellationToken, bool keepUrl = false)
    {
        if (!this.Permitted(url, out var reason))
        {
            this.notes.Add($"Could not open chapter page {url}: {reason}.");
            return null;
        }

        if (this.checkFailed)
        {
            return null;
        }

        this.lastBusy = false;
        try
        {
            await limiter.AcquireAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
            var (finalUrl, json) = await this.ProbeOnceMoreAfterCheckAsync(url, script, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            log?.Invoke($"scan: examined chapter page {url}");
            var found = JsonSerializer.Deserialize<ContentProbe>(json, Json);
            return keepUrl && found is not null ? found with { FinalUrl = finalUrl } : found;
        }
        catch (HumanCheckException)
        {
            log?.Invoke($"scan: the check on {url} did not pass");
            this.notes.Add($"The security check on {url} did not pass.");
            this.checkFailed = true;
            return null;
        }
        catch (PageException exception)
        {
            log?.Invoke($"scan: could not read {url}: {exception.Message}");
            this.lastBusy = IsBusy(exception);
            return null;
        }
    }

    private ScanResult Result(string novelUrl, string title, string? problem, Obstacle obstacle = Obstacle.None) => new()
    {
        NovelUrl = novelUrl,
        BookTitle = title,
        Chapters = [.. this.chapters],
        Notes = [.. this.notes],
        Problem = problem,
        Obstacle = obstacle,
        PagesRead = this.visited.Count + this.indexPagesRead,
        PositionalNumbers = this.positional,
        Skipped = this.skipped.ToHashSet(),
    };

    private sealed record ListPage(string Url, ListProbe Probe, string FinalUrl = "");

    internal sealed record ListProbe
    {
        public string Title { get; init; } = "";

        public List<ChapterLink> Chapters { get; init; } = [];

        public List<Link> Lists { get; init; } = [];

        public List<PageLink> Pages { get; init; } = [];

        public string? FirstPage { get; init; }

        public int? IndexPages { get; init; }

        public List<Link> Firsts { get; init; } = [];

        public string? Key { get; init; }

        /// <summary>How many chapters the site says the book has, when a page says so.</summary>
        public int? Total { get; init; }

        public bool Challenge { get; init; }

        public bool SignIn { get; init; }
    }

    internal sealed record ChapterLink(string Url, int Number, string Title, string? Key = null);

    internal sealed record Link(string Url, string Text);

    internal sealed record PageLink(string Url, string Text, string Pattern);

    internal sealed record ContentProbe
    {
        public string? Content { get; init; }

        public int ContentChars { get; init; }

        public string? Title { get; init; }

        public string? TitleText { get; init; }

        public string? FinalUrl { get; init; }

        public string? Canonical { get; init; }

        public string? Next { get; init; }

        public string? Prev { get; init; }

        public bool Challenge { get; init; }

        public bool Locked { get; init; }
    }
}
