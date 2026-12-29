using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TocExtractor.App.Scanning;
using TocExtractor.App.Session;
using TocExtractor.Core.Pages;
using TocExtractor.Core.Politeness;

namespace TocExtractor.App.Pipeline;

/// <summary>Read a user-selected chapter bundle entirely from memory. No URL from a file is opened.</summary>
public sealed partial class ChromeBook : IPageSource
{
    private readonly Dictionary<string, ChapterPage> pages = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 6 };
    private sealed record Bundle(string Format, string Slug, int First, int Last, List<Row?>? Chapters);
    private sealed record Row(int Number, string Title, string Body, string? ChapterId);

    public ScanResult Scan { get; }

    [GeneratedRegex(@"\A[a-z0-9][-a-z0-9]{0,179}\z", RegexOptions.CultureInvariant)]
    private static partial Regex BookSlug();

    [GeneratedRegex(@"\A[0-9]{1,24}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PortalBookId();

    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PortalChapterId();

    public static async Task<ChromeBook> LoadAsync(string file, CancellationToken token)
    {
        try
        {
            await using var stream = File.OpenRead(file);
            if (stream.Length is 0 or > 16 * 1024 * 1024)
            {
                throw new SessionException("Choose a nonempty .tocbook file up to 16 MB.");
            }

            var data = await JsonSerializer.DeserializeAsync<Bundle>(stream, Json, token).ConfigureAwait(false);
            return new ChromeBook(data);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new SessionException("Could not read the Chrome export. Choose a .tocbook file from Open Chapters.", error);
        }
    }

    private ChromeBook(Bundle? data)
    {
        var portal = data?.Format == "toc-open-fq-1";
        if (data is null || string.IsNullOrEmpty(data.Slug)
            || !(portal ? PortalBookId() : BookSlug()).IsMatch(data.Slug)
            || data.First is < 1 or > 100000 || data.Last < data.First || data.Last > 100000
            || data.Chapters is not { Count: > 0 and <= 1000 } rows || rows.Count != data.Last - data.First + 1)
        {
            throw new SessionException("The Chrome export is incomplete. Export a continuous range of chapters.");
        }

        var book = data.Format switch
        {
            "toc-open-1" => $"https://freewebnovel.com/novel/{data.Slug}",
            "toc-open-fq-1" => $"https://fictionzone.net/omniportal/fq/{data.Slug}",
            "toc-open-fanmtl-1" => $"https://www.fanmtl.com/novel/{data.Slug}.html",
            "toc-open-mtl-1" => $"https://mtl-novel.com/novel/{data.Slug}/",
            "toc-open-grisia-1" => $"https://grisianovel.com/novel/{data.Slug}",
            "toc-open-ping-1" => $"https://novelping.com/book/{data.Slug}",
            _ => throw new SessionException("Unknown Chrome export format. Check that the desktop app supports this site."),
        };
        var chapters = new List<ScannedChapter>(rows.Count);
        var bodies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var n = data.First + chapters.Count;
            if (row is null || row.Number != n || string.IsNullOrWhiteSpace(row.Title) || row.Title.Length > 300
                || row.Title.Any(char.IsControl) || ChapterNumbers.FromTitle(row.Title) != n
                || string.IsNullOrWhiteSpace(row.Body) || row.Body.Length is < 100 or > 500000
                || !bodies.Add(row.Body.Trim()))
            {
                throw new SessionException($"Chapter {n} is missing, out of order or repeated. Check the original tabs and export again.");
            }

            // Used as the chapter's identity in the local checkpoint only.
            if (portal && (row.ChapterId is null || !PortalChapterId().IsMatch(row.ChapterId)))
            {
                throw new SessionException($"Invalid Fictionzone chapter ID at chapter {n}.");
            }

            var number = n.ToString(CultureInfo.InvariantCulture);
            var key = data.Format switch
            {
                "toc-open-fq-1" => $"{book}/{row.ChapterId}",
                "toc-open-fanmtl-1" => $"https://www.fanmtl.com/novel/{data.Slug}_{number}.html",
                "toc-open-mtl-1" => $"{book}chapter-{number}/",
                "toc-open-grisia-1" => $"{book}/chapters/{number}",
                _ => $"{book}/chapter-{number}",
            };
            if (!this.pages.TryAdd(key, new ChapterPage(key, key, row.Title, row.Body)))
            {
                throw new SessionException($"Repeated chapter ID at chapter {n}.");
            }

            chapters.Add(new ScannedChapter(n, row.Title, key));
        }

        this.Scan = new ScanResult
        {
            NovelUrl = book,
            BookTitle = portal ? $"Fictionzone {data.Slug}" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(data.Slug.Replace('-', ' ')),
            Chapters = chapters,
            Layout = new ChapterLayout("h1", "article", null, null),
            Notes = ["Local Chrome export. Only chapters in the file are available."],
        };
    }

    public RangePreview Preview(int first, int last)
    {
        var plan = RangePlanner.Plan(this.Scan, first, last, predict: false);
        return new RangePreview(plan, Math.Min(first, last), Math.Max(first, last),
            plan.Problem ?? $"{plan.Requested} chapters from the local Chrome export.", false);
    }

    public Task<RangeResult> SaveAsync(RangePreview preview, string output, SessionSettings settings,
        bool text, bool pdf, bool force, IPipelineObserver observer, CancellationToken token)
    {
        var request = new RangeRequest
        {
            Scan = this.Scan,
            Plan = preview.Plan,
            From = preview.From,
            To = preview.To,
            OutputRoot = Path.Combine(output, "Chrome imports"),
            WriteText = text,
            WritePdf = pdf,
            Force = force,
            Headings = settings.BookHeadings,
            ForSpeech = settings.ForSpeech,
            Fetch = settings.ToFetchOptions(false) with
            {
                MinDelay = TimeSpan.Zero,
                MaxDelay = TimeSpan.Zero,
                WaitAfterLoad = TimeSpan.Zero,
                Retries = 0,
                MaxLinks = null,
            },
        };
        // The page source can only look up exact in-memory keys. Avoid DNS
        // and network pacing when the computer is offline.
        return RangePipeline.RunAsync(request, this, new UrlGuard(allowPrivateHosts: true),
            RobotsPolicy.Missing(new Uri(this.Scan.NovelUrl).GetLeftPart(UriPartial.Authority)), new RateLimiter(TimeSpan.Zero), observer,
            new ChromiumPdfWriter(DesktopBrowser.Current.Channel), cancellationToken: token);
    }

    public Task<ChapterPage> LoadChapterAsync(string url, string titleSelector, string contentSelector, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(this.pages.TryGetValue(url, out var row) ? row : throw new PageException("Chapter missing from Chrome export."));
    }

    public Task<string> OpenPageAsync(string url, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<TocPage> LoadTocAsync(string url, string linkSelector, bool captureHtml = false, string? screenshotPath = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<bool> HasSessionCookiesAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
