using System.Collections.Concurrent;
using TocExtractor.App.Scanning;
using TocExtractor.Browser;
using TocExtractor.Core.Pages;
using TocExtractor.Core.Politeness;

namespace TocExtractor.App.Session;

/// <summary>
/// The one browser every extraction in the app shares, and each site's pace.
/// </summary>
/// <remarks>
/// <para>
/// One browser, not one per extraction: the persistent profile that keeps a
/// sign-in can only be open in one browser at a time. Each extraction gets
/// its own tabs from it, opened as they are needed, so several books on
/// several sites are read at the same time without waiting for each other.
/// </para>
/// <para>
/// One pace per site, not per extraction: two books from the same site share
/// its rate limiter, so running them together never asks more of that site
/// than one would. Books on different sites do not slow each other down.
/// </para>
/// </remarks>
public sealed class BrowserHost(NovelEnvironment environment) : IAsyncDisposable
{
    /// <summary>The most tabs open at once, across every extraction: as many as this machine can carry.</summary>
    public static int MostTabs => MachineBudget.MostTabs;

    /// <summary>How long a tab can sit unused before it is closed.</summary>
    public static readonly TimeSpan IdleTabsCloseAfter = TimeSpan.FromSeconds(30);

    /// <summary>Whether a launch failed because the browser from an earlier run still holds the profile.</summary>
    /// <remarks>
    /// macOS and Linux Chromium refuse with a ProcessSingleton error. Windows
    /// Chromium instead hands the launch to the running browser, says it is
    /// "Opening in existing browser session", and exits.
    /// </remarks>
    public static bool EarlierBrowserStillOpen(string message) =>
        message.Contains("ProcessSingleton", StringComparison.Ordinal)
        || message.Contains("Opening in existing browser session", StringComparison.Ordinal);

    /// <summary>How long a finished scan is lent to other extractions of the same book.</summary>
    public static readonly TimeSpan ScanKeptFor = TimeSpan.FromMinutes(20);

    // Ready scans by book address and sign-in. Saving 50 chapters at a time
    // in three extractions read the same eight list pages three times, at
    // the careful pace of a site shared with the saves already running: the
    // third scan took six and a half minutes and slowed the other two.
    private readonly ConcurrentDictionary<(string Url, bool SignedIn), (ScanResult Scan, object Owner, DateTimeOffset When)> scans = new();

    /// <summary>A ready scan of this book another extraction made in the last <see cref="ScanKeptFor"/>, or null.</summary>
    /// <remarks>An extraction scanning again gets a fresh scan: that is how it looks for new chapters.</remarks>
    public ScanResult? RecentScan(string url, bool signedIn, object asker, DateTimeOffset now)
    {
        return this.scans.TryGetValue((url, signedIn), out var kept)
            && !ReferenceEquals(kept.Owner, asker) && now - kept.When < ScanKeptFor && kept.Scan.Ready
            ? kept.Scan
            : null;
    }

    // Scans running now, by book address and sign-in.
    private readonly ConcurrentDictionary<(string Url, bool SignedIn), (Task<ScanResult> Scan, object Owner)> running = new();

    /// <summary>
    /// A scan of this book another extraction is making right now, or null.
    /// </summary>
    /// <remarks>
    /// Two extractions of one book opened together (101-150 and 151-200) both
    /// read its whole chapter list at the same moment: novelfire answered
    /// "too many requests" to one of them on the novel page itself, three
    /// times, and that scan ended "The novel page could not be read".
    /// </remarks>
    public Task<ScanResult>? RunningScan(string url, bool signedIn, object asker) =>
        this.running.TryGetValue((url, signedIn), out var scan) && !ReferenceEquals(scan.Owner, asker) && !scan.Scan.IsCompleted
            ? scan.Scan
            : null;

    /// <summary>
    /// Another extraction's scan of this book that is running now, to wait
    /// for; or null, and <paramref name="scan"/> is now the running one.
    /// </summary>
    /// <remarks>
    /// One step, not a look and then a claim: two extractions opened together
    /// both waited for the browser to start, both looked, found nothing yet,
    /// and both read the whole list.
    /// </remarks>
    public Task<ScanResult>? JoinOrStartScan(string url, bool signedIn, object owner, Task<ScanResult> scan)
    {
        lock (this.running)
        {
            if (this.RunningScan(url, signedIn, owner) is { } theirs)
            {
                return theirs;
            }

            this.running[(url, signedIn)] = (scan, owner);
            return null;
        }
    }

    /// <summary>The scan <paramref name="owner"/> started has ended.</summary>
    public void EndScan(string url, bool signedIn, object owner)
    {
        lock (this.running)
        {
            if (this.running.TryGetValue((url, signedIn), out var scan) && ReferenceEquals(scan.Owner, owner))
            {
                this.running.TryRemove((url, signedIn), out _);
            }
        }
    }

    /// <summary>Keep a ready scan for other extractions of the same book.</summary>
    public void KeepScan(string url, bool signedIn, object owner, ScanResult scan, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(scan);
        if (scan.Ready)
        {
            this.scans[(url, signedIn)] = (scan, owner, now);
        }
        else
        {
            this.scans.TryRemove((url, signedIn), out _);
        }
    }

    private readonly SemaphoreSlim starting = new(1, 1);
    private readonly ConcurrentDictionary<string, RateLimiter> limiters = new(StringComparer.OrdinalIgnoreCase);
    private IPageSource? source;
    private TimeSpan budget = TimeSpan.FromSeconds(25);
    private bool disposed;

    public NovelEnvironment Environment { get; } = environment ?? throw new ArgumentNullException(nameof(environment));

    /// <summary>Screens every address the browser is asked to open.</summary>
    public UrlGuard Guard { get; } = new(false, new CachingHostResolver(environment.Resolver ?? SystemHostResolver.Instance));

    /// <summary>Whether the browser is open now.</summary>
    public bool IsOpen => this.source is not null and not BrowserPageSource { IsClosed: true };

    /// <summary>
    /// The shared browser as every extraction sees it: each call goes to the
    /// browser open at that moment, so if the browser is closed mid-run the
    /// next page opens a new one and the run carries on.
    /// </summary>
    public async Task<IPageSource> SourceAsync(TimeSpan pageBudget, CancellationToken cancellationToken)
    {
        this.budget = pageBudget;
        await this.CurrentAsync(cancellationToken).ConfigureAwait(false);
        return new HostedSource(this);
    }

    /// <summary>The person has started using the browser window, to sign in.</summary>
    public void PersonArrived() => (this.source as BrowserPageSource)?.PersonArrived();

    /// <summary>The person has finished with the browser window.</summary>
    public void PersonLeft() => (this.source as BrowserPageSource)?.PersonLeft();

    /// <summary>The browser open now, started the first time it is asked for, and again if it was closed.</summary>
    internal async Task<IPageSource> CurrentAsync(CancellationToken cancellationToken)
    {
        var pageBudget = this.budget;
        await this.starting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (this.source is BrowserPageSource { IsClosed: true } gone)
            {
                // The person closed the browser window. Start a fresh one.
                this.source = null;
                await gone.DisposeAsync().ConfigureAwait(false);
            }

            if (this.source is { } open)
            {
                return open;
            }

            Directory.CreateDirectory(this.Environment.BrowserProfileDirectory);
            var options = new BrowserPageSourceOptions
            {
                Headless = false,
                Channel = this.Environment.BrowserChannel,
                UserDataDirectory = this.Environment.BrowserProfileDirectory,
                OperationBudget = pageBudget,
                MaxPages = 1,
                GrowTo = MostTabs,
                TitleFallback = true,
                LightPages = true,
                IdleTabsCloseAfter = IdleTabsCloseAfter,
                MemoryTight = MachineBudget.MemoryTight,
                TabsWhenTight = MachineBudget.FewestTabs,
                MemoryCritical = MachineBudget.MemoryCritical,
            };

            try
            {
                // Retry a stalled cold launch inside the shared startup lock.
                // StartAsync disposes the first driver before returning a failure.
                try
                {
                    this.source = await this.Environment.StartSource(this.Guard, options, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    this.source = await this.Environment.StartSource(this.Guard, options, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (TimeoutException exception)
            {
                throw new SessionException("Could not start the browser. Close any TOC Extractor browser windows and scan again.", exception);
            }
            catch (Microsoft.Playwright.PlaywrightException exception)
            {
                throw new SessionException(
                    BrowserHost.EarlierBrowserStillOpen(exception.Message)
                        ? "The browser from an earlier run is still open. Close it and try again."
                        : $"Could not start the browser: {exception.Message.Split('\n')[0]}",
                    exception);
            }

            return this.source;
        }
        finally
        {
            this.starting.Release();
        }
    }

    /// <summary>Raised when a site's pace is slowed after a check, with the site and the new wait between pages.</summary>
    public event EventHandler<(string Site, TimeSpan Interval)>? Slowed;

    private readonly ConcurrentDictionary<string, TimeSpan> slowed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The wait between pages a site has been slowed to after a check, or null if it has not been.</summary>
    public TimeSpan? SlowedFor(string url) =>
        this.slowed.TryGetValue(Robots.OriginOf(url), out var interval)
            ? interval
            : this.Environment.SitePaces.IsCareful(url) ? SitePaces.CarefulEvery : null;

    /// <summary>Record that a site's pace was slowed, and tell every extraction reading it.</summary>
    public void MarkSlowed(string url, TimeSpan interval)
    {
        var site = Robots.OriginOf(url);
        this.slowed[site] = interval;
        this.Slowed?.Invoke(this, (site, interval));
    }

    /// <summary>
    /// The pace for one site, shared by every extraction reading it. A slower
    /// minimum asked for later raises it; a faster one never lowers it.
    /// </summary>
    public RateLimiter LimiterFor(string url, TimeSpan minDelay)
    {
        var site = new Uri(url);
        var limiter = this.limiters.GetOrAdd(Robots.OriginOf(url), _ => new RateLimiter(minDelay));

        // A site known to ask for checks starts careful; one the person set
        // back to fast does not.
        this.Environment.SitePaces.Apply(limiter, url);
        if (minDelay > limiter.IntervalFor(site))
        {
            limiter.SetHostInterval(site, minDelay);
        }

        return limiter;
    }

    public async Task CloseAsync()
    {
        await this.starting.WaitAsync().ConfigureAwait(false);
        try
        {
            var closing = this.source;
            this.source = null;
            if (closing is not null)
            {
                await closing.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            this.starting.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed)
        {
            return;
        }

        await this.CloseAsync().ConfigureAwait(false);
        this.disposed = true;
        this.starting.Dispose();
    }

    /// <summary>Forwards every call to whichever browser is open when it is made.</summary>
    private sealed class HostedSource(BrowserHost host) : IPageSource, IPageProbe, IHumanGate
    {
        public async Task<string> OpenPageAsync(string url, CancellationToken cancellationToken = default) =>
            await (await this.CurrentAsync(cancellationToken).ConfigureAwait(false)).OpenPageAsync(url, cancellationToken).ConfigureAwait(false);

        public async Task<bool> HasSessionCookiesAsync(CancellationToken cancellationToken = default) =>
            await (await this.CurrentAsync(cancellationToken).ConfigureAwait(false)).HasSessionCookiesAsync(cancellationToken).ConfigureAwait(false);

        public async Task<bool> HasSessionCookiesAsync(string? siteUrl, CancellationToken cancellationToken = default) =>
            await (await this.CurrentAsync(cancellationToken).ConfigureAwait(false)).HasSessionCookiesAsync(siteUrl, cancellationToken).ConfigureAwait(false);

        public async Task<TocPage> LoadTocAsync(
            string url,
            string linkSelector,
            bool captureHtml = false,
            string? screenshotPath = null,
            CancellationToken cancellationToken = default) =>
            await (await this.CurrentAsync(cancellationToken).ConfigureAwait(false))
                .LoadTocAsync(url, linkSelector, captureHtml, screenshotPath, cancellationToken).ConfigureAwait(false);

        public async Task<ChapterPage> LoadChapterAsync(
            string url,
            string titleSelector,
            string contentSelector,
            CancellationToken cancellationToken = default) =>
            await (await this.CurrentAsync(cancellationToken).ConfigureAwait(false))
                .LoadChapterAsync(url, titleSelector, contentSelector, cancellationToken).ConfigureAwait(false);

        public async Task<ChapterPage> LoadChapterAsync(
            string url,
            string titleSelector,
            string contentSelector,
            string nextSelector,
            CancellationToken cancellationToken) =>
            await (await this.CurrentAsync(cancellationToken).ConfigureAwait(false))
                .LoadChapterAsync(url, titleSelector, contentSelector, nextSelector, cancellationToken).ConfigureAwait(false);

        public async Task<(string FinalUrl, string Json)> ProbeAsync(
            string url,
            string script,
            TimeSpan settle,
            CancellationToken cancellationToken = default) =>
            await (await this.CurrentAsync(cancellationToken).ConfigureAwait(false) is IPageProbe probe
                    ? probe
                    : throw new InvalidOperationException("this browser cannot inspect pages"))
                .ProbeAsync(url, script, settle, cancellationToken).ConfigureAwait(false);

        public async Task<(int Status, string Json)> PostIndexAsync(string url, string json, CancellationToken cancellationToken) =>
            await (await this.CurrentAsync(cancellationToken).ConfigureAwait(false) is IPageProbe probe
                    ? probe
                    : throw new InvalidOperationException("this browser cannot inspect pages"))
                .PostIndexAsync(url, json, cancellationToken).ConfigureAwait(false);

        public async Task<bool> WaitForPersonAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            await this.CurrentAsync(cancellationToken).ConfigureAwait(false) is IHumanGate gate
            && await gate.WaitForPersonAsync(timeout, cancellationToken).ConfigureAwait(false);

        public async Task<bool> WaitForPersonAsync(string? siteUrl, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            await this.CurrentAsync(cancellationToken).ConfigureAwait(false) is IHumanGate gate
            && await gate.WaitForPersonAsync(siteUrl, timeout, cancellationToken).ConfigureAwait(false);

        public async Task<bool> WaitForSignInAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            await this.CurrentAsync(cancellationToken).ConfigureAwait(false) is IHumanGate gate
            && await gate.WaitForSignInAsync(timeout, cancellationToken).ConfigureAwait(false);

        public async Task<bool> WaitForSignInAsync(string? siteUrl, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            await this.CurrentAsync(cancellationToken).ConfigureAwait(false) is IHumanGate gate
            && await gate.WaitForSignInAsync(siteUrl, timeout, cancellationToken).ConfigureAwait(false);

        public async Task<bool> ShowCheckAsync() =>
            await this.CurrentAsync(CancellationToken.None).ConfigureAwait(false) is IHumanGate gate
            && await gate.ShowCheckAsync().ConfigureAwait(false);

        /// <summary>Nothing to release: the host owns the browser.</summary>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private async Task<IPageSource> CurrentAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await host.CurrentAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SessionException exception)
            {
                // Inside a run, a browser that cannot be reopened is a page
                // failure, which the fetch loop records and retries.
                throw new PageException(exception.Message, exception);
            }
        }
    }
}
