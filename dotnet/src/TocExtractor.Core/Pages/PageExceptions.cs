using TocExtractor.Core.Politeness;

namespace TocExtractor.Core.Pages;

/// <summary>Anything that went wrong loading a page.</summary>
/// <remarks>
/// Named for the .NET convention rather than Python's <c>PageError</c>. The
/// hierarchy is the fetch loop's whole retry vocabulary: everything a page
/// source can throw is translated into one of these before it leaves, so the
/// retry rules are written against this set alone and nothing else can reach
/// them.
/// </remarks>
public class PageException : Exception
{
    public PageException()
    {
    }

    public PageException(string message)
        : base(message)
    {
    }

    public PageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The site answered "too many requests" or a server error (HTTP 429, 5xx), as the browser source words it.</summary>
    public bool IsSiteBusy =>
        this.GetType() == typeof(PageException) && this.Message.EndsWith(", busy", StringComparison.Ordinal);

    /// <summary>How long every reader of a busy site waits before trying it again, by attempt: 6s, 20s, 40s, then a minute.</summary>
    public static TimeSpan BusyWait(int attempt) =>
        TimeSpan.FromSeconds(attempt switch { <= 1 => 6, 2 => 20, 3 => 40, _ => 60 });

    /// <summary>
    /// Tries for a page the site keeps saying it is busy for, more than for a
    /// dropped connection: on 2.6.11 five tries at 2 to 8 seconds apart lost
    /// novelfire's chapter 777 to five 429s in a row. Six at
    /// <see cref="BusyWait"/> spans about three minutes.
    /// </summary>
    public const int BusyAttempts = 6;
}

/// <summary>The page did not load, or a selector did not resolve, in time.</summary>
/// <remarks>Distinct because it is the one failure the fetch loop retries by default.</remarks>
public sealed class PageTimeoutException : PageException
{
    public PageTimeoutException()
    {
    }

    public PageTimeoutException(string message)
        : base(message)
    {
    }

    public PageTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A navigation, or one of its redirect hops, was refused by the URL guard.</summary>
/// <remarks>
/// Never retried: the target is disallowed and trying again cannot change that.
/// Carries the offending hop rather than the originally requested URL, because
/// with a redirect chain those differ and only the hop is actionable.
/// </remarks>
public sealed class PageBlockedException : PageException
{
    public PageBlockedException(string url, RejectionReason reason, string detail = "")
        : base(detail.Length == 0
            ? $"blocked {url}: {reason.ToWireValue()}"
            : $"blocked {url}: {reason.ToWireValue()} ({detail})")
    {
        this.Url = url;
        this.Reason = reason;
        this.Detail = detail;
    }

    public PageBlockedException()
        : base()
    {
        this.Url = "";
        this.Detail = "";
    }

    public PageBlockedException(string message)
        : base(message)
    {
        this.Url = "";
        this.Detail = "";
    }

    public PageBlockedException(string message, Exception innerException)
        : base(message, innerException)
    {
        this.Url = "";
        this.Detail = "";
    }

    public string Url { get; }

    public RejectionReason Reason { get; }

    public string Detail { get; }
}

/// <summary>This page source cannot produce HTML dumps or screenshots.</summary>
public sealed class CaptureUnsupportedException : PageException
{
    public CaptureUnsupportedException()
    {
    }

    public CaptureUnsupportedException(string message)
        : base(message)
    {
    }

    public CaptureUnsupportedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A selector matched nothing on an otherwise healthy page.</summary>
/// <remarks>
/// Separate from a timeout so the fetch loop does not burn retries on a page
/// that loaded correctly and simply does not contain what was asked for.
/// </remarks>
public sealed class SelectorNotFoundException : PageException
{
    public SelectorNotFoundException()
    {
    }

    public SelectorNotFoundException(string message)
        : base(message)
    {
    }

    public SelectorNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The site answered that it has no page at the address (HTTP 404 or 410).</summary>
/// <remarks>
/// Never read as a chapter. fanmtl's "not found" page goes back a page in
/// the tab's history three seconds later, and with tabs shared between
/// books that was another book's chapter: it was saved as this one. Tried
/// once more, as a busy site can answer wrongly once, then reported missing.
/// </remarks>
public sealed class PageNotFoundException : PageException
{
    public PageNotFoundException()
    {
    }

    public PageNotFoundException(string message)
        : base(message)
    {
    }

    public PageNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The site showed a "verify you are human" page instead of the one asked for.</summary>
/// <remarks>
/// Not a failure of the chapter and never retried on its own: loading again
/// just shows the check again, and faster. The fetch loop pauses and asks the
/// person to complete it in the visible browser, then carries on.
/// </remarks>
public sealed class HumanCheckException : PageException
{
    public HumanCheckException()
    {
    }

    public HumanCheckException(string message)
        : base(message)
    {
    }

    public HumanCheckException(string message, bool needsSignIn)
        : base(message)
    {
        this.NeedsSignIn = needsSignIn;
    }

    /// <summary>
    /// True when the page is locked to visitors rather than checking them: it
    /// shows part of the chapter and asks the reader to sign in for the rest.
    /// Waiting ends when the browser carries an account, not when a check
    /// widget goes away.
    /// </summary>
    public bool NeedsSignIn { get; }

    public HumanCheckException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
