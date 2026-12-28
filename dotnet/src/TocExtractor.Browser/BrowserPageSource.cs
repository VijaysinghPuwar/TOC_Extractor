using System.Diagnostics;
using Microsoft.Playwright;
using TocExtractor.Core.Links;
using TocExtractor.Core.Pages;
using TocExtractor.Core.Politeness;

namespace TocExtractor.Browser;

/// <summary>The Playwright-backed page source.</summary>
/// <remarks>
/// <para>
/// The only type that touches a browser driver. Everything it can throw is
/// translated into the page-exception vocabulary before it leaves.
/// </para>
/// <para>
/// The route handling is more involved than a reader would expect, for a
/// measured reason: a route handler fires once per navigation, not once per
/// redirect hop. Chromium follows redirects internally, so a handler that only
/// inspects the first request never sees where the chain actually ended.
/// Neither fetching then fulfilling, nor observing requests, fixes it — the
/// first does not re-enter the handler, the second sees every hop but cannot
/// block. So the redirect loop lives in the handler: fetch with no redirects,
/// validate the Location target, repeat, and abort the moment a hop is
/// disallowed.
/// </para>
/// <para>
/// Two consequences fall out. The page's own idea of its URL becomes wrong,
/// because the final body is fulfilled at the originally requested URL and the
/// browser never learns a redirect happened — so the final URL is tracked in
/// the handler and reported from there. And only navigations are fulfilled:
/// proxying every subresource would make cookie, encoding and cache fidelity
/// this type's problem for no security gain, whereas screening and aborting
/// needs no proxying at all.
/// </para>
/// </remarks>
public sealed partial class BrowserPageSource : IPageSource, IPageProbe, IHumanGate
{
    private const int MaxRedirectHops = 20;

    /// <summary>The least time a probe watches a page before trusting a stable answer.</summary>
    private static readonly TimeSpan MinimumSettle = TimeSpan.FromSeconds(1.5);

    /// <summary>The longest the contents page waits for its first chapter link.</summary>
    private static readonly TimeSpan LinkWait = TimeSpan.FromSeconds(10);

    /// <summary>Whether a page is a site's "verify you are human" page rather than content.</summary>
    /// <remarks>
    /// The wording alone is not enough, since a chapter can mention a
    /// security check. Everyday words ("just a moment", "attention
    /// required") count only as the page's own title, which is where check
    /// pages put them: a short chapter whose story said "tensed for just a
    /// moment" held a save for a person with nothing to do. Wording only a
    /// check uses counts in the text of a short page, or next to an actual
    /// challenge widget, as every real check page has.
    /// </remarks>
    internal const string HumanCheckScript = """
        () => {
          const body = document.body ? document.body.innerText : '';
          const title = (document.title || '').trim().toLowerCase();
          const text = body.slice(0, 4000).toLowerCase();
          const titled = /^(?:just a moment|attention required|security check|one more step|checking your browser|verify(?:ing)? you are (?:a )?human|are you a robot|human verification|ddos-guard)/.test(title);
          const says = /verify you are (?:a )?human|checking your browser before|checking if the site connection is secure|needs to review the security of your connection|abnormal activity|if you are human, click|are you a robot\?|try another captcha|complete the security check/.test(text);
          const widget = !!document.querySelector('iframe[src*="challenges.cloudflare.com"], .cf-turnstile, #challenge-form, #cf-challenge-running, .g-recaptcha, .h-captcha, [data-sitekey]');
          return (titled && (body.length < 6000 || widget)) || (says && (body.length < 2000 || widget));
        }
        """;

    /// <summary>Whether a check page says the check itself cannot finish, so no click will pass it.</summary>
    /// <remarks>
    /// Cloudflare shows this when the site behind it is failing: the box is
    /// there, but verification never completes, for a person either.
    /// </remarks>
    internal const string BrokenCheckScript = """
        () => {
          const body = document.body ? document.body.innerText.slice(0, 4000) : '';
          return /unable to connect to the website|preventing the security verification process from completing/i.test(body);
        }
        """;

    /// <summary>Whether a chapter page shows only part of the chapter until the reader signs in.</summary>
    /// <remarks>
    /// Saving such a page would write half a chapter that looks complete.
    /// The wording has to sit next to something that signs in (a login link,
    /// button or form), so a story that mentions logging in does not count.
    /// </remarks>
    internal const string LockedScript = """
        () => {
          const says = new RegExp([
            'log ?in to (?:access|read|continue|unlock|view)',
            'sign in to (?:access|read|continue|unlock|view)',
            'unlock (?:this|the) chapter', 'this chapter is locked',
            'register to (?:read|continue)',
          ].join('|'), 'i');
          const signs = 'a[href*="login"], a[href*="signin"], a[href*="sign-in"], '
            + 'a[href*="auth"], button, form, input[type=password]';
          for (const el of document.querySelectorAll('div, section, p, span, h2, h3, h4')) {
            const text = (el.innerText || '').trim();
            if (text.length > 400 || !says.test(text)) continue;
            const box = el.closest('section, div') || el;
            if (box.querySelector(signs)) return true;
          }
          return false;
        }
        """;

    /// <summary>Reads a chapter's text the way a reader sees it.</summary>
    /// <remarks>
    /// Inside the content element, anything that is not the story is removed
    /// first: scripts, frames and ad slots, buttons, forms and navigation,
    /// share and comment widgets, and "next" or "previous" bars, which on real
    /// sites sit in the same container as the text. Only descendants are
    /// removed, never the element itself. Kept identical to READABLE_TEXT_JS
    /// in browser.py, so both implementations save the same text.
    /// </remarks>
    internal const string ReadableTextScript = """
        (element) => {
          const junk = [
            'script', 'style', 'noscript', 'template', 'iframe', 'frame', 'object',
            'embed', 'ins', 'video', 'audio', 'canvas', 'svg', 'button', 'select',
            'form', 'nav', 'aside', '[hidden]', '[aria-hidden="true"]',
            '[role="navigation"]', '[role="complementary"]',
            '#article div[id^="bg-ssp-"]', '#article div[id^="pf-"]',
          ].join(', ');
          const marker = new RegExp(
            '(?:^|[\\s_-])(?:ads?|adsbygoogle|advert\\w*|sponsor\\w*|banner|promo\\w*'
            + '|share|sharing|social|comments?|disqus|related|recommend\\w*|newsletter'
            + '|subscribe|popup|modal|cookie\\w*|chapter-?nav\\w*|nav|navigation'
            + '|pagination|pager|breadcrumbs?|toolbar|prev|next|notice|notif\\w*'
            + '|report\\w*|tips?|feedback|rating|donat\\w*)(?:[\\s_-]|$)',
            'i');
          for (const node of element.querySelectorAll(junk)) node.remove();
          for (const node of element.querySelectorAll('[class], [id]')) {
            const names = (node.getAttribute('class') || '') + ' '
              + (node.getAttribute('id') || '');
            if (marker.test(names)) node.remove();
          }
          // Zero-width characters some sites put between words.
          return element.innerText.replace(/[\u200B-\u200D\u2060\uFEFF]/g, '');
        }
        """;

    private readonly UrlScreen screen;
    private readonly BrowserPageSourceOptions options;
    private readonly List<PageSlot> slots = [];
    private readonly SemaphoreSlim available;
    private readonly ConcurrentQueueOfSlots pool = new();
    private readonly SemaphoreSlim growing = new(1, 1);

    // Tabs showing a site's check, kept for the person until it is passed.
    private readonly List<PageSlot> held = [];

    private readonly CancellationTokenSource stopTidying = new();
    private Task tidying = Task.CompletedTask;
    private IPlaywright? playwright;
    private int people;
    private volatile bool closed;

    // Set first thing when the source is torn down: a book still waiting on a
    // person, or a page still loading, hands its tab back afterwards, and the
    // pool's semaphore is gone by then.
    private volatile bool disposed;

    // The site being read, for telling its own cookies from ad networks'.
    private string? siteUrl;
    private IBrowser? browser;
    private IBrowserContext? context;

    public BrowserPageSource(UrlGuard guard, BrowserPageSourceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(guard);

        this.options = options ?? new BrowserPageSourceOptions();
        this.screen = new UrlScreen(guard);
        this.available = new SemaphoreSlim(0);
    }

    public static async Task<BrowserPageSource> StartAsync(
        UrlGuard guard,
        BrowserPageSourceOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var source = new BrowserPageSource(guard, options);
        try
        {
            await source.StartAsync(cancellationToken).ConfigureAwait(false);
            return source;
        }
        catch
        {
            // Starting is not atomic: the driver process can be up before the
            // browser launch fails. Tearing down here is what stops that
            // process outliving the run. Python starts the source outside the
            // block that owns its disposal and leaks the driver on this path.
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        this.playwright = await Microsoft.Playwright.Playwright.CreateAsync().ConfigureAwait(false);
        var chromium = this.playwright.Chromium;

        if (this.options.UserDataDirectory is { } profile)
        {
            // A persistent profile, so a manual sign-in survives between runs.
            // Playwright returns a context directly, with no browser to close.
            this.context = await chromium.LaunchPersistentContextAsync(
                profile,
                new BrowserTypeLaunchPersistentContextOptions
                {
                    Headless = this.options.Headless,
                    Channel = this.options.Channel,
                    UserAgent = this.options.UserAgent,
                    Timeout = 30000,
                }).ConfigureAwait(false);
        }
        else
        {
            this.browser = await chromium.LaunchAsync(
                new BrowserTypeLaunchOptions { Headless = this.options.Headless, Channel = this.options.Channel }).ConfigureAwait(false);
            this.context = await this.browser.NewContextAsync(
                new BrowserNewContextOptions
                {
                    UserAgent = this.options.UserAgent,
                    StorageStatePath = this.options.StorageStatePath,
                }).ConfigureAwait(false);
        }

        // Ad scripts on reading sites open pop-up tabs. While the app is
        // working on its own they are closed as they appear; while a person
        // is using the window (signing in, passing a check) nothing is touched.
        // Only pages another page opened count: the app's own worker pages
        // raise the same event and have no opener.
        this.context.Page += async (_, popup) =>
        {
            try
            {
                if (!this.PersonAtWindow && await popup.OpenerAsync().ConfigureAwait(false) is not null)
                {
                    await popup.CloseAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
            {
                // Already gone.
            }
        };

        // The person can close the browser window; every later call would
        // then fail, so the owner needs to know to start a new one.
        this.context.Close += (_, _) => this.closed = true;

        var budget = (float)this.options.OperationBudget.TotalMilliseconds;
        this.context.SetDefaultNavigationTimeout(budget);
        this.context.SetDefaultTimeout(budget);

        for (var i = 0; i < Math.Max(1, this.options.MaxPages); i++)
        {
            await this.AddSlotAsync().ConfigureAwait(false);
        }

        if (this.options is { GrowTo: not null, IdleTabsCloseAfter: { } idle })
        {
            this.tidying = this.TidyEveryAsync(idle, this.stopTidying.Token);
        }
    }

    /// <summary>True once the browser has gone away, closed by the person or crashed.</summary>
    public bool IsClosed => this.closed || this.context is null;

    private async Task AddSlotAsync()
    {
        var slot = await this.NewSlotAsync().ConfigureAwait(false);
        lock (this.slots)
        {
            this.slots.Add(slot);
        }

        this.pool.Add(slot);
        this.available.Release();
    }

    private async Task<PageSlot> NewSlotAsync()
    {
        var page = await this.context!.NewPageAsync().ConfigureAwait(false);
        var slot = new PageSlot(page);
        page.Crash += (_, _) => slot.Crashed = true;

        // Bound to its slot, so redirect state cannot be attributed to a
        // navigation happening on another page.
        await page.RouteAsync("**/*", route => this.HandleRouteAsync(slot, route))
            .ConfigureAwait(false);
        return slot;
    }

    /// <summary>
    /// A fresh tab in place of one that was closed or crashed.
    /// </summary>
    /// <remarks>
    /// A tab can go away under the app: the person closes it, a site's script
    /// closes it, or it crashes. Handing the dead tab out again would fail
    /// every later chapter at once, so it is replaced before it is used.
    /// </remarks>
    private async Task<PageSlot> HealAsync(PageSlot slot)
    {
        if (!slot.Page.IsClosed && !slot.Crashed && !slot.Dirty)
        {
            return slot;
        }

        if (this.IsClosed)
        {
            this.Release(slot);
            throw new PageException("the browser was closed");
        }

        PageSlot fresh;
        try
        {
            fresh = await this.NewSlotAsync().ConfigureAwait(false);
        }
        catch (PlaywrightException exception)
        {
            this.Release(slot);
            throw new PageException($"the browser tab was closed and a new one could not be opened: {exception.Message}", exception);
        }

        if (!slot.Page.IsClosed)
        {
            try
            {
                await slot.Page.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
            {
                // Crashed tabs can refuse to close; it is out of the pool either way.
            }
        }

        lock (this.slots)
        {
            var at = this.slots.IndexOf(slot);
            if (at >= 0)
            {
                this.slots[at] = fresh;
            }
            else
            {
                this.slots.Add(fresh);
            }
        }

        return fresh;
    }

    public async ValueTask DisposeAsync()
    {
        this.disposed = true;
        await this.stopTidying.CancelAsync().ConfigureAwait(false);
        try
        {
            await this.tidying.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped, as asked.
        }

        this.stopTidying.Dispose();
        foreach (var closable in new IAsyncDisposable?[] { this.context, this.browser })
        {
            if (closable is null)
            {
                continue;
            }

            try
            {
                await closable.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
            {
                // Teardown must not mask whatever caused it.
            }
        }

        if (this.playwright is not null)
        {
            this.playwright.Dispose();
        }

        this.playwright = null;
        this.browser = null;
        this.context = null;
        lock (this.slots)
        {
            this.slots.Clear();
        }

        this.available.Dispose();
        this.growing.Dispose();
    }

    // -- routing -------------------------------------------------------------

    private async Task HandleRouteAsync(PageSlot slot, IRoute route)
    {
        // Playwright never awaits a route handler's task, so anything thrown
        // here was only ever reported by the finalizer, as an unobserved
        // exception, while the request it held hung. Every failure ends the
        // request instead.
        try
        {
            await this.RouteAsync(slot, route).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
            if (IsMainFrame(route.Request) && slot.Navigation is { } nav)
            {
                nav.TransportError ??= exception.Message;
            }

            try
            {
                await route.AbortAsync("failed").ConfigureAwait(false);
            }
            catch (Exception again) when (again is PlaywrightException or TimeoutException or ObjectDisposedException or InvalidOperationException)
            {
                // Already answered, or the tab is gone: nothing is waiting on it.
            }
        }
    }

    private async Task RouteAsync(PageSlot slot, IRoute route)
    {
        var request = route.Request;
        var verdict = this.screen.Check(request.Url);

        if (request.ResourceType != "document")
        {
            // Screened but never proxied. A scraped page carrying an image on a
            // private address would otherwise fire a blind request into the
            // user's network; aborting needs no fulfilment.
            if (verdict.Allowed && this.Skippable(slot, request.ResourceType))
            {
                await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
            }
            else if (verdict.Allowed)
            {
                await route.ContinueAsync().ConfigureAwait(false);
            }
            else
            {
                await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
            }

            return;
        }

        // Only the tab's own page is the chapter. An ad frame inside it is a
        // document too, and is screened hop by hop the same way, but where it
        // ends up is not where the chapter ended up: counting it recorded
        // chapters as "redirected" to ad servers, and failed a whole chapter
        // when an ad hopped somewhere refused.
        // A verification page can reload itself while the person owns the
        // tab. Keep the actual destination of that document too. Fulfilment
        // leaves the original address in the location bar after a redirect.
        var nav = IsMainFrame(request) ? slot.Navigation ?? new GuardedNavigation() : null;
        if (nav is not null)
        {
            slot.Document = nav;
        }

        if (!verdict.Allowed)
        {
            if (nav is not null)
            {
                nav.Blocked = Blocked(request.Url, verdict);
            }

            await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
            return;
        }

        await this.FollowRedirectsAsync(route, request.Url, nav).ConfigureAwait(false);
    }

    /// <summary>A status that means "try again later": too many requests, or a server error.</summary>
    /// <remarks>Kept identical to is_busy_status in browser.py.</remarks>
    internal static bool IsBusyStatus(int status) => status is 429 or (>= 500 and <= 599);

    internal static bool IsNotFoundStatus(int status) => status is 404 or 410;

    private static bool IsMainFrame(IRequest request)
    {
        try
        {
            return request.Frame.ParentFrame is null;
        }
        catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
        {
            // No frame to ask (a worker's request): not the page itself.
            return false;
        }
    }

    /// <summary>Whether a part of a page can be left out: see <see cref="BrowserPageSourceOptions.LightPages"/>.</summary>
    private bool Skippable(PageSlot slot, string resourceType) =>
        this.options.LightPages
        && resourceType is "image" or "media" or "font"
        && !slot.HeldForPerson
        && !this.PersonAtWindow;

    private async Task FollowRedirectsAsync(IRoute route, string url, GuardedNavigation? nav)
    {
        for (var hop = 0; hop < MaxRedirectHops; hop++)
        {
            nav?.Hops.Add(url);

            IAPIResponse response;
            try
            {
                response = await route.FetchAsync(
                    new RouteFetchOptions { Url = url, MaxRedirects = 0 }).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
            {
                // A fetch that never answers ends in System.TimeoutException,
                // not a PlaywrightException. Uncaught, the route was left
                // unanswered, so the page sat until its own navigation timed
                // out, and the exception surfaced later as an unobserved task.
                //
                // The connection was refused, reset, or never answered. That is
                // a transport failure, not a policy one, and the difference
                // decides whether the chapter is retried: a blocked page never
                // is, on the reasoning that a disallowed target stays
                // disallowed. A refused connection does not stay refused. Under
                // load - a busy site, or a machine with no memory left - this is
                // the common failure, and reporting it as blocked abandoned the
                // chapter on the first attempt while the retry budget went
                // unspent.
                if (nav is not null)
                {
                    nav.TransportError = exception.Message;
                }

                await route.AbortAsync("failed").ConfigureAwait(false);
                return;
            }

            var location = response.Headers.TryGetValue("location", out var header) ? header : null;
            if (response.Status is >= 300 and < 400 && !string.IsNullOrEmpty(location))
            {
                url = new Uri(new Uri(url), location).AbsoluteUri;
                var verdict = this.screen.Check(url);
                if (!verdict.Allowed)
                {
                    // The case a pre-flight string check cannot catch: a
                    // permitted host redirecting somewhere never vetted.
                    if (nav is not null)
                    {
                        nav.Blocked = Blocked(url, verdict);
                    }

                    await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
                    return;
                }

                continue;
            }

            if (nav is not null)
            {
                nav.FinalUrl = url;
                nav.Status = response.Status;
            }

            await route.FulfillAsync(new RouteFulfillOptions { Response = response })
                .ConfigureAwait(false);
            return;
        }

        if (nav is not null)
        {
            nav.Blocked = new PageBlockedException(
                url, RejectionReason.Malformed, "too many redirects");
        }

        await route.AbortAsync("failed").ConfigureAwait(false);
    }

    /// <summary>
    /// The rejection, carrying the reason the screen recorded.
    /// </summary>
    /// <remarks>
    /// Python caches only whether a URL passed, so from the second sighting
    /// onward the reason is gone and this fallback fires for everything —
    /// a loopback address gets reported as a malformed URL.
    /// </remarks>
    private static PageBlockedException Blocked(string url, UrlVerdict verdict) =>
        new(url, verdict.Reason ?? RejectionReason.Malformed, verdict.Detail);

    // -- navigation ----------------------------------------------------------

    private async Task<PageSlot> AcquireAsync(CancellationToken cancellationToken, string? url = null)
    {
        if (this.context is null)
        {
            throw new PageException("page source is not started; call StartAsync first");
        }

        // Every page busy: with room to grow, open another rather than wait,
        // so one book's work never queues behind another's.
        if (!await this.available.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            await this.GrowAsync(cancellationToken).ConfigureAwait(false);
            await this.available.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await this.HealAsync(this.pool.Take(url)).ConfigureAwait(false);
    }

    private async Task GrowAsync(CancellationToken cancellationToken)
    {
        if (this.options.GrowTo is not { } limit)
        {
            return;
        }

        await this.growing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int open;
            lock (this.slots)
            {
                open = this.slots.Count;
            }

            // At the limit, tabs kept for a check that nobody is waiting on
            // any more are the ones to put back to work.
            if (open >= limit && !this.PersonAtWindow)
            {
                this.ReturnHeld();
            }

            // Short of memory, wait for a tab already open rather than open
            // another, unless every open tab is kept for a check, when
            // waiting would wait on the person.
            int kept;
            lock (this.held)
            {
                kept = this.held.Count;
            }

            var spare = open > kept
                && this.options.MemoryTight?.Invoke() == true
                && (open - kept >= this.options.TabsWhenTight || this.options.MemoryCritical?.Invoke() == true);

            // Another caller may have grown the pool while this one waited.
            if (open < limit && !spare && this.available.CurrentCount == 0 && !this.IsClosed)
            {
                try
                {
                    await this.AddSlotAsync().ConfigureAwait(false);
                }
                catch (PlaywrightException exception)
                {
                    throw new PageException($"could not open another browser tab: {exception.Message}", exception);
                }
            }
        }
        finally
        {
            this.growing.Release();
        }
    }

    private void Release(PageSlot slot)
    {
        // A tab showing a check stays where the person can finish it. Handed
        // back to the pool, another book's work would navigate it away while
        // they were clicking, the check would seem passed, and the site would
        // ask again, over and over. Only a pool that can grow can spare it.
        if (slot.HeldForPerson && this.options.GrowTo is not null)
        {
            lock (this.held)
            {
                this.held.Add(slot);
            }

            return;
        }

        slot.CheckUrl = null;
        slot.IdleSince = Environment.TickCount64;
        this.Return(slot);
    }

    // -- tidying ------------------------------------------------------------

    /// <summary>How long a tab can sit idle before its page is emptied.</summary>
    private static readonly TimeSpan EmptyAfter = TimeSpan.FromSeconds(3);

    private async Task TidyEveryAsync(TimeSpan closeAfter, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await this.TidyAsync(closeAfter, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
            {
                // A tab or the browser went away mid-tidy; the next look starts over.
            }
        }
    }

    /// <summary>
    /// Close tabs nobody has needed for a while, down to one, and empty the
    /// page on a tab that is waiting, so its ads and scripts stop running.
    /// </summary>
    /// <remarks>
    /// Tabs are taken from the pool the same way work takes them, so a tab
    /// is never tidied while a chapter is loading in it. While memory is
    /// short an idle tab is closed sooner. Nothing is touched while the person
    /// is using the window, or on a tab kept for a check.
    /// </remarks>
    internal async Task TidyAsync(TimeSpan closeAfter, CancellationToken cancellationToken = default)
    {
        if (this.IsClosed || this.PersonAtWindow)
        {
            return;
        }

        await this.growing.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<PageSlot> idle = [];
        try
        {
            while (this.available.Wait(0, CancellationToken.None))
            {
                idle.Add(this.pool.Take());
            }

            if (this.options.MemoryTight?.Invoke() == true)
            {
                closeAfter = EmptyAfter;
            }

            var now = Environment.TickCount64;
            idle.Sort((a, b) => a.IdleSince.CompareTo(b.IdleSince));
            List<PageSlot> keep = [];
            for (var i = 0; i < idle.Count; i++)
            {
                var slot = idle[i];
                var waited = TimeSpan.FromMilliseconds(now - slot.IdleSince);

                // A careful site's retry may wait 12-15 seconds in the
                // limiter. Keep the cleared page available through that wait.
                if (slot.ResumeUrl is not null && waited < closeAfter)
                {
                    keep.Add(slot);
                    continue;
                }

                // The newest idle tab always stays, so work never waits for one to open.
                var another = keep.Count + (idle.Count - i - 1) > 0;
                if (another && waited >= closeAfter)
                {
                    lock (this.slots)
                    {
                        this.slots.Remove(slot);
                    }

                    try
                    {
                        await slot.Page.CloseAsync().ConfigureAwait(false);
                    }
                    catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
                    {
                        // Already gone.
                    }

                    continue;
                }

                if (!slot.Emptied && waited >= EmptyAfter && !slot.Page.IsClosed && !slot.Crashed)
                {
                    try
                    {
                        await slot.Page.GotoAsync("about:blank", new PageGotoOptions { Timeout = 5000 }).ConfigureAwait(false);
                        slot.Emptied = true;
                    }
                    catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
                    {
                        // A tab that cannot be emptied is healed when it is next used.
                    }
                }

                keep.Add(slot);
            }

            idle = keep;
        }
        finally
        {
            // Back in the order they came, with their idle times kept.
            foreach (var slot in idle)
            {
                this.Return(slot);
            }

            this.growing.Release();
        }
    }

    /// <summary>How many tabs the app works in, those kept for a check included. For tests.</summary>
    internal int WorkTabs
    {
        get
        {
            lock (this.slots)
            {
                return this.slots.Count;
            }
        }
    }

    /// <summary>
    /// Hand a tab back once its page has been read, emptied first, so the
    /// page's adverts and scripts stop running while it waits for the next.
    /// </summary>
    /// <remarks>
    /// The page was loaded whole and read, adverts included, as a reader
    /// would see it; this is only moving on. A chapter page on a reading
    /// site carries a dozen frames from other sites, each in a browser
    /// process of its own, and a tab left on it kept them all running until
    /// its next chapter: measured, 45 such processes and 6 GB for 40 books at
    /// once, whatever the number of tabs. A tab kept for a check, or any tab
    /// while a person is using the window, is left as it is.
    /// </remarks>
    private async Task EmptyThenReleaseAsync(PageSlot slot)
    {
        var keep = slot.KeepPage;
        slot.KeepPage = false;
        if (this.options.LightPages && !keep && !slot.HeldForPerson && !this.PersonAtWindow && !slot.Page.IsClosed && !slot.Crashed)
        {
            try
            {
                await slot.Page.GotoAsync("about:blank", new PageGotoOptions { Timeout = 5000 }).ConfigureAwait(false);
                slot.Emptied = true;
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
            {
                // Left as it is; the next chapter's navigation replaces it anyway.
            }
        }

        this.Release(slot);
    }

    /// <summary>Tabs kept for a check go back to work: the check is done, or it is no longer waited for.</summary>
    private void ReturnHeld(string? host = null, bool passed = false)
    {
        List<PageSlot> back;
        lock (this.held)
        {
            back = this.held.FindAll(slot => host is null || new Uri(slot.CheckUrl!).Host == host);
            foreach (var slot in back)
            {
                this.held.Remove(slot);
            }
        }

        foreach (var slot in back)
        {
            // Only a completed check can make a failed load usable. A
            // closed tab, another URL or a redirect still needs a fresh load.
            if (passed && slot.Page.Url == slot.CheckUrl && slot.Document?.FinalUrl == slot.CheckUrl)
            {
                slot.ResumeUrl = slot.CheckUrl;
                slot.Dirty = false;
            }

            slot.CheckUrl = null;
            slot.IdleSince = Environment.TickCount64;
            this.Return(slot);
        }
    }

    /// <summary>Put a tab back in the pool, unless the source has been torn down.</summary>
    /// <remarks>
    /// Measured on a real run: the browser was replaced while a book waited
    /// for a check, the wait then handed its tab back, and releasing the old
    /// pool's disposed semaphore crashed that book's save.
    /// </remarks>
    private void Return(PageSlot slot)
    {
        if (this.disposed)
        {
            return;
        }

        this.pool.Add(slot);
        try
        {
            this.available.Release();
        }
        catch (ObjectDisposedException)
        {
            // Torn down between the check and the release: nothing to return to.
        }
    }

    /// <summary>A check on this tab's page: keep the tab for the person, and say so.</summary>
    /// <remarks>
    /// Given where a chapter's story is, a page already showing a story is
    /// never a check: no check page carries the site's own story box, and
    /// taking one for a check held a save for a person with nothing to do.
    /// </remarks>
    private static async Task ThrowIfHumanCheckAsync(PageSlot slot, string url, string? storySelector = null)
    {
        if (await IsHumanCheckAsync(slot.Page).ConfigureAwait(false)
            && !(storySelector is not null && await ShowsStoryAsync(slot.Page, storySelector).ConfigureAwait(false)))
        {
            slot.CheckUrl = url;
            throw new HumanCheckException($"{url}: the site is asking to check that you are human");
        }
    }

    /// <summary>Whether the story box holds a story's worth of text.</summary>
    private static async Task<bool> ShowsStoryAsync(IPage page, string selector)
    {
        try
        {
            return await page.EvaluateAsync<bool>(
                "(sel) => { try { const el = document.querySelector(sel); return !!el && (el.innerText || '').trim().length >= 500; } catch { return false; } }",
                selector).ConfigureAwait(false);
        }
        catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
        {
            return false;
        }
    }

    private async Task<string> GotoAsync(PageSlot slot, string url, TimeSpan remaining)
    {
        this.siteUrl ??= url;
        var verdict = this.screen.Check(url);
        if (!verdict.Allowed)
        {
            throw Blocked(url, verdict);
        }

        var resume = slot.ResumeUrl;
        slot.ResumeUrl = null;
        if (resume == url && slot.Page.Url == url && slot.Document?.FinalUrl == url && !slot.Emptied)
        {
            slot.Status = slot.Document.Status;
            return url;
        }

        var nav = new GuardedNavigation();
        slot.Navigation = nav;
        slot.Emptied = false;
        slot.Status = null;
        try
        {
            await slot.Page.GotoAsync(url, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = Milliseconds(remaining),
            }).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new PageTimeoutException($"{url}: navigation timed out", exception);
        }
        catch (PlaywrightException exception)
        {
            // Prefer the handler's own words: Chromium reports an aborted
            // navigation as a bare net::ERR_FAILED, which says nothing about
            // why. The route handler knows it was a refused connection.
            throw nav.Blocked
                ?? (nav.TransportError is { } transport
                    ? new PageException($"{url}: {transport}", exception)
                    : new PageException($"{url}: {exception.Message}", exception));
        }
        finally
        {
            slot.Navigation = null;
        }

        if (nav.Blocked is not null)
        {
            throw nav.Blocked;
        }

        slot.Status = nav.Status;
        return nav.TransportError is { } failure
            ? throw new PageException($"{url}: {failure}")
            : nav.FinalUrl ?? url;
    }

    public async Task<(int Status, string Json)> PostIndexAsync(string url, string json, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var verdict = this.screen.Check(url);
        if (!verdict.Allowed)
        {
            throw Blocked(url, verdict);
        }

        var context = this.context ?? throw new PageException("The browser was closed.");
        try
        {
            // This is a read-only list query. Never replay its body at a
            // redirect target or copy session credentials into the request.
            var response = await context.APIRequest.PostAsync(url, new()
            {
                MaxRedirects = 0,
                Timeout = Milliseconds(this.options.OperationBudget),
                Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json", ["Accept"] = "application/json" },
                DataString = json,
            }).WaitAsync(cancellationToken).ConfigureAwait(false);
            return (response.Status, response.Ok ? await response.TextAsync().ConfigureAwait(false) : "");
        }
        catch (Exception failure) when (failure is PlaywrightException or TimeoutException)
        {
            throw new PageException("The chapter list request failed.", failure);
        }
    }

    /// <summary>
    /// Open <paramref name="url"/> and run a detection script on it, waiting
    /// until the answer stops changing.
    /// </summary>
    /// <remarks>
    /// Used by the scanner, which has to see a page the way a reader does:
    /// chapter lists that arrive by a second request, content injected after
    /// load. The script is run every half second until two runs in a row
    /// agree, or <paramref name="settle"/> passes, so a list still filling in
    /// is not counted half way. The navigation goes through the same guard
    /// and redirect checks as every other load.
    /// </remarks>
    /// <returns>The final URL and the script's last answer, as JSON.</returns>
    public async Task<(string FinalUrl, string Json)> ProbeAsync(
        string url,
        string script,
        TimeSpan settle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(script);

        var deadline = Stopwatch.StartNew();
        var slot = await this.AcquireAsync(cancellationToken, url).ConfigureAwait(false);
        try
        {
            var finalUrl = await this.GotoAsync(slot, url, this.Remaining(deadline)).ConfigureAwait(false);
            (var mark, finalUrl) = await this.MarkPageAsync(slot.Page, finalUrl, deadline).ConfigureAwait(false);
            await ThrowIfHumanCheckAsync(slot, url).ConfigureAwait(false);

            // As for a chapter: a busy page has nothing on it. Read as one,
            // novelfire's 429s were list pages with no chapters (paging
            // stopped) and a sample chapter with no story, which said "this
            // site may not be supported yet". A failure is retried.
            if (slot.Status is { } status && IsBusyStatus(status))
            {
                throw new PageException(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture, $"{url}: the site answered HTTP {status}, busy"));
            }

            var watch = Stopwatch.StartNew();
            string? previous = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current;
                try
                {
                    current = await slot.Page.EvaluateAsync<string>(script).ConfigureAwait(false);
                }
                catch (PlaywrightException exception)
                {
                    throw new PageException($"{finalUrl}: could not inspect the page: {exception.Message}", exception);
                }

                // A list page that went elsewhere while it settled (a "not
                // found" page going back) would hand over another book's list.
                await ThrowIfPageLeftAsync(slot.Page, mark, url).ConfigureAwait(false);

                // A floor as well as a ceiling: two empty answers half a
                // second apart are not evidence the list is finished loading.
                var floor = settle < MinimumSettle ? settle : MinimumSettle;
                if ((current == previous && watch.Elapsed >= floor) || watch.Elapsed >= settle)
                {
                    return (finalUrl, current);
                }

                previous = current;
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // Released while something may still be in flight on this page.
            // Playwright does not abandon a navigation because the caller
            // stopped waiting, so the next chapter to take this slot can
            // collide with it - Chromium reports "interrupted by another
            // navigation" - and that chapter fails with its retries already
            // spent. Marked here, repaired on the way back out of the pool.
            // Kept identical to _acquire in browser.py.
            slot.Dirty = true;
            throw;
        }
        finally
        {
            await this.EmptyThenReleaseAsync(slot).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<bool> WaitForPersonAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
        this.WaitForPersonAsync(siteUrl: null, timeout, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> WaitForPersonAsync(string? siteUrl, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (this.context is null)
        {
            return false;
        }

        this.PersonArrived();
        var host = siteUrl is not null && Uri.TryCreate(siteUrl, UriKind.Absolute, out var site) ? site.Host : null;
        var passed = false;
        try
        {
            passed = await this.WaitForPersonCoreAsync(host, timeout, cancellationToken).ConfigureAwait(false);
            return passed;
        }
        finally
        {
            this.ReturnHeld(host, passed);
            this.PersonLeft();
        }
    }

    /// <inheritdoc />
    public async Task<bool> ShowCheckAsync()
    {
        if (this.context is not { } context)
        {
            return false;
        }

        foreach (var page in context.Pages.ToArray())
        {
            if (await IsHumanCheckAsync(page).ConfigureAwait(false))
            {
                try
                {
                    await page.BringToFrontAsync().ConfigureAwait(false);
                    return true;
                }
                catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
                {
                    // Gone as it was found; look at the next.
                }
            }
        }

        return false;
    }

    /// <summary>Looks in a row, two seconds apart, that a check must stay gone for.</summary>
    private const int ClearLooks = 3;

    /// <summary>Looks in a row that a check must say it cannot finish before the wait ends.</summary>
    private const int BrokenLooks = 3;

    private async Task<bool> WaitForPersonCoreAsync(string? host, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (this.context is not { } context)
        {
            return false;
        }

        var watch = Stopwatch.StartNew();
        var shown = false;
        var clear = 0;
        var broken = 0;
        // Count new main documents, never polls or widget reloads. One
        // unchanged check must keep waiting for a reader who stepped away.
        var checks = new Dictionary<IPage, HashSet<GuardedNavigation>>();
        while (watch.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blocked = false;
            var failing = false;

            // A copy: with many books at once, tabs open and close during
            // every await below, and the live list cannot be enumerated then.
            foreach (var page in context.Pages.ToArray())
            {
                if (host is not null && (!Uri.TryCreate(page.Url, UriKind.Absolute, out var at) || at.Host != host))
                {
                    continue;
                }

                if (!await IsHumanCheckAsync(page).ConfigureAwait(false))
                {
                    continue;
                }

                // A check that says it cannot finish holds nobody up: no one
                // can pass it. It ends only the wait of the book on its site.
                if (this.RepeatedCheck(page, checks) || await PageSaysAsync(page, BrokenCheckScript).ConfigureAwait(false))
                {
                    failing = true;
                    continue;
                }

                blocked = true;
                if (!shown)
                {
                    // Put the check in front of the person, once.
                    try
                    {
                        await page.BringToFrontAsync().ConfigureAwait(false);
                        shown = true;
                    }
                    catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
                    {
                        // Closed as it was found; the next look shows another.
                    }
                }
            }

            // Allow a final reload to finish before declaring a loop.
            broken = failing ? broken + 1 : 0;
            if (broken >= BrokenLooks)
            {
                return false;
            }

            // A check reloads itself after a click, so one clear look can be the
            // blink between two checks. Only a page that stays clear has passed,
            // and this book's own failing check is never a pass.
            clear = blocked || failing ? 0 : clear + 1;
            if (clear >= ClearLooks)
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private bool RepeatedCheck(IPage page, Dictionary<IPage, HashSet<GuardedNavigation>> checks)
    {
        lock (this.held)
        {
            var slot = this.held.Find(s => s.Page == page);
            if (slot?.Document is not { FinalUrl: { } url } document || url != slot.CheckUrl)
            {
                return false;
            }

            if (!checks.TryGetValue(page, out var documents))
            {
                checks[page] = documents = [];
            }

            documents.Add(document);
            return documents.Count >= 3;
        }
    }

    private static async Task<bool> IsLockedAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<bool>(LockedScript).ConfigureAwait(false);
        }
        catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task<bool> WaitForSignInAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
        this.WaitForSignInAsync(this.siteUrl, timeout, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> WaitForSignInAsync(string? siteUrl, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        this.PersonArrived();
        try
        {
            var watch = Stopwatch.StartNew();
            // A copy: other books open and close tabs while this runs, and the
            // live list then changes under the enumeration.
            if (this.context?.Pages.ToArray() is { Length: > 0 } pages)
            {
                // The tab showing that site, when several sites are open.
                var host = siteUrl is not null && Uri.TryCreate(siteUrl, UriKind.Absolute, out var site) ? site.Host : null;
                var page = pages.FirstOrDefault(p => host is not null && Uri.TryCreate(p.Url, UriKind.Absolute, out var at) && at.Host == host)
                    ?? pages[0];
                try
                {
                    await page.BringToFrontAsync().ConfigureAwait(false);
                }
                catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
                {
                    // Closed as it was found; the wait itself still stands.
                }
            }

            while (watch.Elapsed < timeout)
            {
                if (await this.HasSessionCookiesAsync(siteUrl, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }

                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }

            return false;
        }
        finally
        {
            this.PersonLeft();
        }
    }

    private static async Task<bool> PageSaysAsync(IPage page, string script)
    {
        try
        {
            return await page.EvaluateAsync<bool>(script).ConfigureAwait(false);
        }
        catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
        {
            return false;
        }
    }

    private static async Task<bool> IsHumanCheckAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<bool>(HumanCheckScript).ConfigureAwait(false);
        }
        catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
        {
            // Mid-navigation, which is what passing a check looks like.
            return false;
        }
    }


    public Task<bool> HasSessionCookiesAsync(CancellationToken cancellationToken = default) =>
        this.HasSessionCookiesAsync(this.siteUrl, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> HasSessionCookiesAsync(string? siteUrl, CancellationToken cancellationToken = default)
    {
        if (this.context is null || siteUrl is null)
        {
            return false;
        }

        // Only the site's own cookies: ad networks set user-id cookies on
        // their own domains in the same browser, and those sign no one in.
        try
        {
            var cookies = await this.context.CookiesAsync([siteUrl]).ConfigureAwait(false);
            return cookies.Any(cookie => IsAccountCookie(cookie.Name));
        }
        catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
        {
            // The browser was closed.
            return false;
        }
    }

    /// <summary>
    /// True while a person is using the browser window (signing in, passing a
    /// check). Pop-ups are left alone then; a sign-in can open one.
    /// </summary>
    /// <remarks>
    /// A count, not a flag: with several books saving at once, two can be
    /// waiting for the person together, and the first to finish must not
    /// declare the window free while the other still waits.
    /// </remarks>
    public bool PersonAtWindow => Volatile.Read(ref this.people) > 0;

    /// <summary>The person has started using the window.</summary>
    public void PersonArrived() => Interlocked.Increment(ref this.people);

    /// <summary>The person has finished with the window.</summary>
    public void PersonLeft()
    {
        // Never below zero, whatever order the callers finish in.
        var seen = Volatile.Read(ref this.people);
        while (seen > 0)
        {
            var was = Interlocked.CompareExchange(ref this.people, seen - 1, seen);
            if (was == seen)
            {
                return;
            }

            seen = was;
        }
    }

    /// <summary>How many tabs are open, the app's own included. For tests.</summary>
    internal int OpenTabs => this.context?.Pages.Count ?? 0;

    /// <summary>What every open tab is showing. For tests.</summary>
    internal IReadOnlyList<string> TabUrls => [.. this.context?.Pages.ToArray().Select(page => page.Url) ?? []];

    /// <summary>Close every tab the app works in, as a person clicking their close buttons would. For tests.</summary>
    internal async Task CloseWorkTabsAsync()
    {
        List<PageSlot> open;
        lock (this.slots)
        {
            open = [.. this.slots];
        }

        foreach (var slot in open)
        {
            await slot.Page.CloseAsync().ConfigureAwait(false);
        }
    }

    public async Task<string> OpenPageAsync(string url, CancellationToken cancellationToken = default)
    {
        var slot = await this.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await this.GotoAsync(slot, url, this.options.OperationBudget).ConfigureAwait(false);
        }
        catch
        {
            // Released while something may still be in flight on this page.
            // Playwright does not abandon a navigation because the caller
            // stopped waiting, so the next chapter to take this slot can
            // collide with it - Chromium reports "interrupted by another
            // navigation" - and that chapter fails with its retries already
            // spent. Marked here, repaired on the way back out of the pool.
            // Kept identical to _acquire in browser.py.
            slot.Dirty = true;
            throw;
        }
        finally
        {
            this.Release(slot);
        }
    }

    public async Task<TocPage> LoadTocAsync(
        string url,
        string linkSelector,
        bool captureHtml = false,
        string? screenshotPath = null,
        CancellationToken cancellationToken = default)
    {
        var deadline = Stopwatch.StartNew();
        var slot = await this.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var finalUrl = await this.GotoAsync(slot, url, this.Remaining(deadline)).ConfigureAwait(false);
            var page = slot.Page;
            await ThrowIfHumanCheckAsync(slot, url).ConfigureAwait(false);
            await WaitForLinksAsync(page, linkSelector, this.Remaining(deadline)).ConfigureAwait(false);

            var html = captureHtml ? await page.ContentAsync().ConfigureAwait(false) : null;

            if (screenshotPath is not null)
            {
                var directory = Path.GetDirectoryName(screenshotPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                await page.ScreenshotAsync(new PageScreenshotOptions
                {
                    Path = screenshotPath,
                    FullPage = true,
                }).ConfigureAwait(false);
            }

            var raw = await page.EvalOnSelectorAllAsync<object?[]>(linkSelector, LinkCollector.Script)
                .ConfigureAwait(false);

            return new TocPage(url, finalUrl, raw ?? [], html);
        }
        catch
        {
            // Released while something may still be in flight on this page.
            // Playwright does not abandon a navigation because the caller
            // stopped waiting, so the next chapter to take this slot can
            // collide with it - Chromium reports "interrupted by another
            // navigation" - and that chapter fails with its retries already
            // spent. Marked here, repaired on the way back out of the pool.
            // Kept identical to _acquire in browser.py.
            slot.Dirty = true;
            throw;
        }
        finally
        {
            await this.EmptyThenReleaseAsync(slot).ConfigureAwait(false);
        }
    }

    public Task<ChapterPage> LoadChapterAsync(
        string url,
        string titleSelector,
        string contentSelector,
        CancellationToken cancellationToken = default) =>
        this.LoadChapterAsync(url, titleSelector, contentSelector, nextSelector: null, cancellationToken);

    public async Task<ChapterPage> LoadChapterAsync(
        string url,
        string titleSelector,
        string contentSelector,
        string? nextSelector,
        CancellationToken cancellationToken)
    {
        // One stopwatch for the whole operation. Navigation and both selector
        // reads draw down the same budget, which is what makes the caller's
        // deadline mean what it says. Python hands each of the three the full
        // configured value independently, so the outer cap always fires first
        // and the selector waits can never use the time they were given.
        var deadline = Stopwatch.StartNew();
        var slot = await this.AcquireAsync(cancellationToken, url).ConfigureAwait(false);
        try
        {
            var finalUrl = await this.GotoAsync(slot, url, this.Remaining(deadline)).ConfigureAwait(false);
            (var mark, finalUrl) = await this.MarkPageAsync(slot.Page, finalUrl, deadline).ConfigureAwait(false);
            await ThrowIfHumanCheckAsync(slot, url, contentSelector).ConfigureAwait(false);

            // After the check, which some sites serve as a 503: that one wants
            // the person. Any other busy page has no story, and reading it
            // reported the chapter's selector missing, which is retried once
            // at most: under load a site's 503s lost chapters, each after
            // waiting out the whole selector budget. This is retried with
            // backoff, as a refused connection is.
            if (slot.Status is { } status && IsBusyStatus(status))
            {
                throw new PageException(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture, $"{url}: the site answered HTTP {status}, busy"));
            }

            // Before any wait: fanmtl's "not found" page goes back a page
            // three seconds after it loads, and the selector wait would then
            // read whatever the tab showed before, another book's chapter.
            if (slot.Status is { } missing && IsNotFoundStatus(missing))
            {
                throw new PageNotFoundException(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture, $"{url}: the site has no page here (HTTP {missing})"));
            }

            string title;
            if (this.options.TitleFallback)
            {
                // The story first, with the whole budget: a page still filling
                // in is not a page without a title. Then the title, briefly.
                await WaitAttachedAsync(slot.Page, contentSelector, finalUrl, this.Remaining(deadline)).ConfigureAwait(false);
                title = await ReadTitleOrFallbackAsync(slot.Page, titleSelector, finalUrl).ConfigureAwait(false);
            }
            else
            {
                title = await ReadFieldAsync(slot.Page, titleSelector, finalUrl, this.Remaining(deadline))
                    .ConfigureAwait(false);
            }

            if (await IsLockedAsync(slot.Page).ConfigureAwait(false))
            {
                // Left showing, so the person is shown this site to sign in on.
                slot.KeepPage = true;
                throw new HumanCheckException(
                    $"{url}: the site shows only part of this chapter unless you are signed in", needsSignIn: true);
            }

            // Before the body: reading the body removes navigation from the
            // page, and the next link is navigation.
            var next = nextSelector is null
                ? null
                : await NextLinkAsync(slot.Page, nextSelector).ConfigureAwait(false);

            // Before the body: reading the body removes ads and menus from
            // the page, and this is the whole box, to check nothing else went.
            var whole = await PageTextAsync(slot.Page, contentSelector).ConfigureAwait(false);

            var body = await ReadFieldAsync(slot.Page, contentSelector, finalUrl, this.Remaining(deadline), readable: true)
                .ConfigureAwait(false);

            // A page that went somewhere else while it was read (back in the
            // tab's history, or a script's redirect) showed another page's
            // text, perhaps another book's: never saved as this chapter.
            await ThrowIfPageLeftAsync(slot.Page, mark, url).ConfigureAwait(false);

            return new ChapterPage(url, finalUrl, title, body, next) { PageText = whole };
        }
        catch
        {
            // Released while something may still be in flight on this page.
            // Playwright does not abandon a navigation because the caller
            // stopped waiting, so the next chapter to take this slot can
            // collide with it - Chromium reports "interrupted by another
            // navigation" - and that chapter fails with its retries already
            // spent. Marked here, repaired on the way back out of the pool.
            // Kept identical to _acquire in browser.py.
            slot.Dirty = true;
            throw;
        }
        finally
        {
            await this.EmptyThenReleaseAsync(slot).ConfigureAwait(false);
        }
    }

    /// <summary>Mark the document just loaded, so a later read can tell it is still the one showing.</summary>
    /// <remarks>
    /// Not the address: after a redirect the tab keeps the address asked for,
    /// and some sites rewrite the address of a page they keep showing. Going
    /// to any other page, back in the history included, replaces the document
    /// and its mark with it.
    ///
    /// A page that moves on before it is marked is waited for when it moves
    /// to the same address on another host: novelfire sends some chapters to
    /// readnovel.site, which a script sends on to novelphoenix.com at once,
    /// the same /novel/book/chapter-221. Failing those spent an attempt on a
    /// fifth of novelfire's chapters, and three in a row lost the chapter.
    /// Anywhere else (another chapter, the home page) still fails, and every
    /// document the tab opens is screened on the way, this one included.
    /// Kept identical to _mark_page in browser.py.
    /// </remarks>
    /// <returns>The mark, and the address of the page it was put on.</returns>
    private async Task<(string Mark, string FinalUrl)> MarkPageAsync(IPage page, string url, Stopwatch deadline)
    {
        for (var hop = 0; ; hop++)
        {
            var mark = Guid.NewGuid().ToString("N");
            try
            {
                await page.EvaluateAsync("m => { window.__tocExtractorPage = m; }", mark).ConfigureAwait(false);
                return (mark, url);
            }
            catch (PlaywrightException exception)
            {
                if (hop >= MaxMirrorHops)
                {
                    throw new PageException($"{url}: the page went on to another before it could be read: {exception.Message}", exception);
                }

                // Not a wait for the load state: the page that left had
                // already loaded, so that returned at once. A function wait
                // is run again in each new document until one has loaded.
                try
                {
                    await page.WaitForFunctionAsync("() => document.readyState !== 'loading'", null, new PageWaitForFunctionOptions
                    {
                        Timeout = Milliseconds(this.Remaining(deadline)),
                    }).ConfigureAwait(false);
                }
                catch (Exception waiting) when (waiting is PlaywrightException or TimeoutException)
                {
                    throw new PageException($"{url}: the page went on to another and did not finish loading: {waiting.Message}", exception);
                }

                if (!SameAddressElsewhere(url, page.Url))
                {
                    throw new PageException($"{url}: the page went on to {page.Url} before it could be read: {exception.Message}", exception);
                }

                url = page.Url;
            }
        }
    }

    /// <summary>The most times a page may move on to a mirror before it is marked.</summary>
    private const int MaxMirrorHops = 2;

    /// <summary>Whether <paramref name="next"/> is the page at <paramref name="url"/>'s path, on any web host.</summary>
    /// <remarks>Kept identical to _same_address_elsewhere in browser.py.</remarks>
    internal static bool SameAddressElsewhere(string url, string next) =>
        Uri.TryCreate(url, UriKind.Absolute, out var from)
        && Uri.TryCreate(next, UriKind.Absolute, out var to)
        && to.Scheme is "http" or "https"
        && from.AbsolutePath.Trim('/').Length > 0
        && string.Equals(from.AbsolutePath.TrimEnd('/'), to.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);

    private static async Task ThrowIfPageLeftAsync(IPage page, string mark, string url)
    {
        bool same;
        try
        {
            same = await page.EvaluateAsync<bool>("m => window.__tocExtractorPage === m", mark).ConfigureAwait(false);
        }
        catch (PlaywrightException exception)
        {
            throw new PageException($"{url}: the page went on to another while it was read: {exception.Message}", exception);
        }

        if (!same)
        {
            throw new PageException($"{url}: the page went on to {page.Url} while it was read, so its text is not this chapter's");
        }
    }

    /// <summary>Where the page's next-chapter link points, or null if it has none.</summary>
    /// <remarks>
    /// The last chapter often keeps the button but points it nowhere useful:
    /// at "#", at "javascript:;", or back at the contents page. Only a real web
    /// address counts, and it is resolved against the page, as a click would be.
    /// </remarks>
    private static async Task<string?> NextLinkAsync(IPage page, string nextSelector)
    {
        try
        {
            var href = await page.EvaluateAsync<string?>(
                """
                selector => {
                  const link = document.querySelector(selector);
                  if (!link) return null;
                  const raw = link.getAttribute('href');
                  if (!raw || raw.startsWith('#') || raw.toLowerCase().startsWith('javascript:')) return null;
                  try { return new URL(raw, document.baseURI).href; } catch (e) { return null; }
                }
                """,
                nextSelector).ConfigureAwait(false);
            return href is not null && (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                ? href
                : null;
        }
        catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
        {
            // An invalid selector is the person's to fix; the preview says so.
            return null;
        }
    }

    /// <summary>The story box's whole text, as a reader sees it, before anything is removed; null if it cannot be read.</summary>
    private static async Task<string?> PageTextAsync(IPage page, string selector)
    {
        try
        {
            var raw = await page.EvaluateAsync<string?>(
                "selector => { const box = document.querySelector(selector); return box ? box.innerText : null; }",
                selector).ConfigureAwait(false);
            // Match ReadableTextScript before notice detection. Otherwise
            // an invisible separator hides a site name on just one side.
            return raw is null ? null : ZeroWidth().Replace(raw, "");
        }
        catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
        {
            // The check is skipped for this chapter; the chapter itself is not.
            return null;
        }
    }

    private static async Task WaitAttachedAsync(IPage page, string selector, string url, TimeSpan remaining)
    {
        try
        {
            await page.WaitForSelectorAsync(selector, new PageWaitForSelectorOptions
            {
                State = WaitForSelectorState.Attached,
                Timeout = Milliseconds(remaining),
            }).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new SelectorNotFoundException($"{selector} matched nothing on {url}", exception);
        }
        catch (PlaywrightException exception)
        {
            throw new PageException($"{url}: {exception.Message}", exception);
        }
    }

    /// <summary>The chapter's title, or failing that the page's own title, so one oddly laid out page never costs its chapter.</summary>
    private static async Task<string> ReadTitleOrFallbackAsync(IPage page, string selector, string url)
    {
        try
        {
            return await ReadFieldAsync(page, selector, url, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (SelectorNotFoundException)
        {
            try
            {
                return FirstLine(await page.TitleAsync().ConfigureAwait(false));
            }
            catch (Exception ignored) when (ignored is PlaywrightException or TimeoutException)
            {
                return "";
            }
        }
    }

    private static async Task<string> ReadFieldAsync(
        IPage page, string selector, string url, TimeSpan remaining, bool readable = false)
    {
        // A wait, not a bare read. On a hydrated page the element is
        // legitimately absent for a moment after the DOM is ready, and a bare
        // read would raise "not found" — which the fetch loop is told never to
        // retry. Without the wait, "do not retry" encodes a permanent verdict
        // on a transient condition.
        IElementHandle? element;
        try
        {
            element = await page.WaitForSelectorAsync(selector, new PageWaitForSelectorOptions
            {
                State = WaitForSelectorState.Attached,
                Timeout = Milliseconds(remaining),
            }).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new SelectorNotFoundException($"{selector} matched nothing on {url}", exception);
        }
        catch (PlaywrightException exception)
        {
            throw new PageException($"{url}: {exception.Message}", exception);
        }

        if (element is null)
        {
            throw new SelectorNotFoundException($"{selector} matched nothing on {url}");
        }

        try
        {
            return readable
                ? await element.EvaluateAsync<string>(ReadableTextScript).ConfigureAwait(false)
                : FirstLine(await element.InnerTextAsync().ConfigureAwait(false));
        }
        catch (PlaywrightException exception)
        {
            throw new PageException($"{url}: reading {selector}: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Give a chapter list that arrives after the page has loaded a moment to
    /// appear.
    /// </summary>
    /// <remarks>
    /// Many sites fetch their chapter list with a second request once the page
    /// is up, so reading links the instant navigation finishes finds none and
    /// reports an empty book. Chapter pages already wait for their selectors;
    /// the contents page now does the same. It is not an error if nothing
    /// arrives: a selector that matches nothing is reported as zero links, as
    /// before, just after a short wait rather than immediately.
    /// </remarks>
    private static async Task WaitForLinksAsync(IPage page, string linkSelector, TimeSpan remaining)
    {
        var wait = remaining < LinkWait ? remaining : LinkWait;
        if (wait <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await page.WaitForSelectorAsync(
                linkSelector,
                new PageWaitForSelectorOptions
                {
                    State = WaitForSelectorState.Attached,
                    Timeout = (float)wait.TotalMilliseconds,
                }).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Nothing matched in time; the count below will say so.
        }
    }

    /// <summary>A cookie name that sign-in sets, as opposed to analytics or a visitor id.</summary>
    /// <remarks>
    /// Not "any cookie": nearly every site sets analytics, Cloudflare or
    /// visitor cookies before anyone signs in, and treating those as a sign-in
    /// would switch the robots.txt override on for everyone. Kept identical to
    /// is_account_cookie in browser.py.
    /// </remarks>
    internal static bool IsAccountCookie(string name) =>
        !AnonymousCookie().IsMatch(name) && AccountCookie().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex("[\u200B-\u200D\u2060\uFEFF]")]
    private static partial System.Text.RegularExpressions.Regex ZeroWidth();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:user_?id|userid|member|logged|login|auth|remember|access_?token|refresh_?token|jwt|wordpress_logged_in|dle_user_id|dle_password|xf_user|ips4_member_id|phpbb\d*_u|bb_userid|sessionid_account)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AccountCookie();

    // The unanchored part: set for every visitor by sign-in libraries before
    // anyone signs in (NextAuth: next-auth.csrf-token, next-auth.callback-url).
    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:_ga|_gid|_gat|_fbp|_ym|__cf|cf_|_cf|_pk|__utm|_hj|viewed|__stripe|phpsessid|laravel_session|ci_session|xsrf-token|csrftoken|__gads|__gpi|_clck|_clsk)|csrf|callback-?url|pkce|nonce", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AnonymousCookie();

    /// <summary>A title is one line. Headings often carry the book name or a date under it.</summary>
    internal static string FirstLine(string text)
    {
        text = ZeroWidth().Replace(text, "");
        foreach (var line in text.Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                return line.Trim();
            }
        }

        return text.Trim();
    }

    private TimeSpan Remaining(Stopwatch deadline)
    {
        var left = this.options.OperationBudget - deadline.Elapsed;
        return left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1);
    }

    private static float Milliseconds(TimeSpan value) => (float)Math.Max(1, value.TotalMilliseconds);

    private sealed class GuardedNavigation
    {
        internal string? FinalUrl { get; set; }

        internal PageBlockedException? Blocked { get; set; }

        /// <summary>
        /// A refused, reset or unanswered connection, kept apart from
        /// <see cref="Blocked"/> because the two get opposite treatment: a
        /// blocked page is never retried, a transport failure is. Kept
        /// identical to _GuardedNavigation.transport_error in Python.
        /// </summary>
        internal string? TransportError { get; set; }

        /// <summary>The HTTP status of the response delivered to the page.</summary>
        internal int? Status { get; set; }

        internal List<string> Hops { get; } = [];
    }

    /// <summary>One page plus the navigation currently in flight on it.</summary>
    /// <remarks>
    /// The fetch loop is concurrent, so the source must be too. Two navigations
    /// on one page abort each other, and a single shared navigation field would
    /// attribute one redirect chain to another. Both are per-slot for that
    /// reason.
    /// </remarks>
    private sealed class PageSlot(IPage page)
    {
        internal IPage Page { get; } = page;

        internal GuardedNavigation? Navigation { get; set; }

        internal GuardedNavigation? Document { get; set; }

        internal string? CheckUrl { get; set; }

        internal string? ResumeUrl { get; set; }

        /// <summary>The status the page's last navigation answered with.</summary>
        internal int? Status { get; set; }

        internal bool Crashed { get; set; }

        /// <summary>
        /// Set when this slot was released while something may still have been
        /// in flight on it. The page is replaced before anyone navigates it
        /// again. Kept identical to _PageSlot.dirty in browser.py.
        /// </summary>
        internal bool Dirty { get; set; }

        /// <summary>The page is a site's check, which the person has to finish on this tab.</summary>
        internal bool HeldForPerson => this.CheckUrl is not null;

        /// <summary>When the tab was last handed back, from <see cref="Environment.TickCount64"/>.</summary>
        internal long IdleSince { get; set; } = Environment.TickCount64;

        /// <summary>The page on this tab is wanted after it is read (a sign-in the person must do there): not emptied.</summary>
        internal bool KeepPage { get; set; }

        /// <summary>The tab shows an empty page, so nothing on it is running.</summary>
        internal bool Emptied { get; set; }
    }

    private sealed class ConcurrentQueueOfSlots
    {
        private readonly List<PageSlot> queue = [];

        internal void Add(PageSlot slot)
        {
            lock (this.queue)
            {
                this.queue.Add(slot);
            }
        }

        internal PageSlot Take(string? url = null)
        {
            lock (this.queue)
            {
                // Prefer the tab the person just cleared for this URL.
                var index = url is null ? -1 : this.queue.FindIndex(s => s.ResumeUrl == url);
                if (index < 0)
                {
                    index = Math.Max(0, this.queue.FindIndex(s => s.ResumeUrl is null));
                }

                var slot = this.queue[index];
                this.queue.RemoveAt(index);
                return slot;
            }
        }
    }
}
