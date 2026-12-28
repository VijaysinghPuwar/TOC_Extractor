using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TocExtractor.Core.Pages;

namespace TocExtractor.App.Scanning;

public sealed partial class NovelScanner
{
    private const string IndexUrl = "https://fictionzone.net/api/__api_party/fictionzone";
    private int indexPagesRead;

    private static readonly JsonSerializerOptions IndexJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    // The source key and chapter IDs can exceed JavaScript's exact integer
    // range. Keep them as text from the address through to the saved links.
    [GeneratedRegex(@"^/omniportal/fq/([0-9]{1,24})/?$")]
    private static partial Regex OmniportalPath();

    private static string? OmniportalBook(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == "https://fictionzone.net"
        && OmniportalPath().Match(uri.AbsolutePath) is { Success: true } match ? match.Groups[1].Value : null;

    private async Task<string?> ReadOmniportalAsync(string book, CancellationToken token)
    {
        if (!this.Permitted(IndexUrl, out var reason))
        {
            return reason == RobotsReason ? RobotsRefused : "The chapter list address is not allowed.";
        }

        var endpoint = new Uri(IndexUrl);
        var rows = new SortedDictionary<int, ScannedChapter>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        const string Incomplete = "Fictionzone did not return a complete chapter list. Scan the book again.";
        int? firstLocked = null;
        for (var page = 1; page <= MaxListPages; page++)
        {
            var query = new Dictionary<string, string>
            {
                ["source_id"] = "fq",
                ["source_key"] = book,
                ["translate"] = "en",
                ["engine"] = "google-trans",
            };
            if (page > 1)
            {
                query["page"] = page.ToString(CultureInfo.InvariantCulture);
            }

            await limiter.AcquireAsync(endpoint, token).ConfigureAwait(false);
            var request = JsonSerializer.Serialize(new
            {
                path = "/omniportal/novels/chapters",
                method = "GET",
                query,
                headers = new[] { new[] { "x-request-time", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) } },
            });
            IndexData? data;
            try
            {
                var (status, json) = await probe.PostIndexAsync(IndexUrl, request, token).ConfigureAwait(false);
                this.indexPagesRead++;
                log?.Invoke($"scan: Fictionzone chapter list page {page}, HTTP {status}");
                if (status is 429 or >= 500)
                {
                    limiter.Busy(endpoint, BusyWait(1));
                    return "Fictionzone is busy. Wait a few minutes before scanning this book again.";
                }

                if (status is 401 or 403)
                {
                    return "Fictionzone refused its chapter list. Check access in the browser and scan again.";
                }

                data = status == 200 ? JsonSerializer.Deserialize<IndexResponse>(json, IndexJson)?.Data : null;
            }
            catch (Exception failure) when (failure is JsonException or PageException)
            {
                log?.Invoke($"scan: Fictionzone chapter list page {page}: {failure.Message}");
                return Incomplete;
            }

            if (data?.Chapters is not { Count: > 0 } entries)
            {
                return Incomplete;
            }

            var before = rows.Count;
            var priorLock = firstLocked;
            foreach (var entry in entries)
            {
                if (entry is null || !int.TryParse(entry.ChapterNumber.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    || number is < 1 or > 100000)
                {
                    return Incomplete;
                }

                if (!entry.Readable)
                {
                    firstLocked = Math.Min(firstLocked ?? number, number);
                    continue;
                }

                var id = entry.ChapterId.ToString();
                if (entry.ChapterId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)
                    || id.Length is 0 or > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                {
                    return Incomplete;
                }

                var url = $"https://fictionzone.net/omniportal/fq/{book}/{id}";
                if (rows.TryGetValue(number, out var prior) && prior.Url == url)
                {
                    continue;
                }

                if (!ids.Add(id) || !rows.TryAdd(number, new ScannedChapter(number, entry.Title ?? $"Chapter {number}", url)))
                {
                    return Incomplete;
                }
            }

            // A missing number must never turn into a guessed URL or a walk
            // through a locked chapter. Offer only a continuous, readable run.
            if (data.Pagination?.HasMore != true)
            {
                if (firstLocked is { } stop)
                {
                    this.notes.Add($"Fictionzone marks chapter {stop} as locked. The range ends before it.");
                }

                var available = rows.Values.TakeWhile(row => firstLocked is null || row.Number < firstLocked).ToList();
                if (available.Count == 0 && firstLocked is not null)
                {
                    return "Fictionzone marks the beginning of this book as locked. Sign in if you have access and scan again.";
                }

                if (available.Count == 0 || available[0].Number != 1 || available[^1].Number != available.Count)
                {
                    return Incomplete;
                }

                this.chapters = available;
                return null;
            }

            if (before == rows.Count && firstLocked == priorLock)
            {
                return Incomplete;
            }
        }

        return Incomplete;
    }

    private sealed record IndexResponse(IndexData? Data);

    private sealed record IndexData(List<IndexEntry?>? Chapters, IndexPagination? Pagination);

    private sealed record IndexPagination(bool HasMore);

    private sealed record IndexEntry(JsonElement ChapterId, JsonElement ChapterNumber, string? Title, string? Status, JsonElement Vip)
    {
        // Some lists use a per-reader status, older ones expose only a VIP flag.
        public bool Readable => Status is not null ? Status == "unlocked"
            : Vip.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False
                || Vip.ToString() is "0" or "false";
    }
}
