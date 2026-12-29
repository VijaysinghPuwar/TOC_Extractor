using System.Text.Json;
using Avalonia.Headless.XUnit;
using TocExtractor.App.Pipeline;
using TocExtractor.App.Session;

namespace TocExtractor.Desktop.Tests;

public sealed class ChromeImportTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Data(string slug = "the-journey", int count = 50, int last = 50, bool duplicate = false, string format = "toc-open-1") =>
        JsonSerializer.Serialize(new
        {
            format,
            slug,
            first = 1,
            last,
            chapters = Enumerable.Range(1, count).Select(n => new
            {
                number = n,
                title = $"Chapter {n}: The journey",
                body = $"Field note {(duplicate ? 1 : n)}. " + string.Concat(Enumerable.Repeat("We walked through the field at dawn before the rain arrived. ", 10)),
            }),
        });

    [Theory]
    [InlineData("toc-open-fanmtl-1", "https://www.fanmtl.com/novel/the-journey.html", "https://www.fanmtl.com/novel/the-journey_50.html")]
    [InlineData("toc-open-mtl-1", "https://mtl-novel.com/novel/the-journey/", "https://mtl-novel.com/novel/the-journey/chapter-50/")]
    [InlineData("toc-open-grisia-1", "https://grisianovel.com/novel/the-journey", "https://grisianovel.com/novel/the-journey/chapters/50")]
    [InlineData("toc-open-ping-1", "https://novelping.com/book/the-journey", "https://novelping.com/book/the-journey/chapter-50")]
    public async Task Imports_keep_the_site_as_part_of_the_local_book_identity(string format, string expectedBook, string expectedChapter)
    {
        var file = Path.Combine(Harness.Scratch(), "book.tocbook");
        await File.WriteAllTextAsync(file, Data(format: format), Token);
        var imported = await ChromeBook.LoadAsync(file, Token);
        Assert.Equal(expectedBook, imported.Scan.NovelUrl);
        Assert.Equal(expectedChapter, imported.Scan.Chapters[^1].Url);
        Assert.Equal(50, imported.Scan.Chapters.Count);
    }

    [Fact]
    public async Task Unknown_export_source_is_rejected()
    {
        var file = Path.Combine(Harness.Scratch(), "bad.tocbook");
        await File.WriteAllTextAsync(file, Data(format: "unexpected"), Token);
        await Assert.ThrowsAsync<SessionException>(() => ChromeBook.LoadAsync(file, Token));
    }

    [AvaloniaFact]
    public async Task Fifty_chapters_from_Chrome_can_be_saved_and_read_without_a_live_scan()
    {
        var h = new Harness();
        await h.StartAsync();
        var imported = Environment.GetEnvironmentVariable("TOC_TEST_BUNDLE");
        var file = Path.Combine(Harness.Scratch(), "book.tocbook");
        if (imported is null)
        {
            await File.WriteAllTextAsync(file, Data(), Token);
        }

        h.Shell.ChromeBookFile = imported ?? file;
        await h.Job.ImportChromeCommand.ExecuteAsync(null);
        Assert.Null(h.Job.Problem);
        Assert.True(h.Job.ScanReady);
        Assert.Equal(50, h.Job.Scan!.Chapters.Count);
        Assert.Equal(1, h.Job.From);
        Assert.Equal(50, h.Job.To);
        h.Job.Pdf = imported is not null;
        await h.Job.SaveCommand.ExecuteAsync(null);
        Harness.Pump();
        Assert.Null(h.Job.Problem);
        Assert.Equal(50, h.Job.SavedCount);
        Assert.Equal(imported is null ? 1 : 2, h.Job.Files.Count);
        var txt = Assert.Single(Directory.GetFiles(h.Output, "*.txt", SearchOption.AllDirectories),
            f => Path.GetFileName(Path.GetDirectoryName(f)) != "Chapters");
        var combined = await File.ReadAllTextAsync(txt, Token);
        var previous = -1;
        for (var n = 1; n <= 50; n++)
        {
            var marker = $"Field note {n}.";
            var pos = combined.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(pos > previous);
            Assert.Equal(pos, combined.LastIndexOf(marker, StringComparison.Ordinal));
            previous = pos;
        }

        if (imported is not null)
        {
            Assert.True(new FileInfo(Path.ChangeExtension(txt, ".pdf")).Length > 1000);
        }

        h.Job.To = 51;
        Assert.False(h.Job.SaveCommand.CanExecute(null));
        h.Job.To = 50;
        h.Job.NovelUrl = "https://example.com/other";
        Assert.False(h.Job.ScanReady);
        Assert.False(h.Job.SaveCommand.CanExecute(null));
        await h.ViewModel.DisposeAsync();
    }

    [Theory]
    [InlineData("9007199254740993000", "9007199254740993002", true)]
    [InlineData("9007199254740993000", "9007199254740993001", false)]
    [InlineData("9007199254740993000", "../wrong", false)]
    [InlineData("9007199254740993000", null, false)]
    [InlineData("bad-book", "9007199254740993002", false)]
    public async Task Fictionzone_imports_only_distinct_exact_ids(string book, string? second, bool valid)
    {
        var file = Path.Combine(Harness.Scratch(), "fq.tocbook");
        var data = JsonSerializer.Serialize(new
        {
            format = "toc-open-fq-1",
            slug = book,
            first = 10,
            last = 11,
            chapters = new[] { "9007199254740993001", second }.Select((id, i) => new
            {
                chapterId = id,
                number = i + 10,
                title = $"Chapter {i + 10}: The journey",
                body = $"Field note {i}. " + new string('a', 150),
            }),
        });
        await File.WriteAllTextAsync(file, data, Token);
        if (!valid)
        {
            await Assert.ThrowsAsync<SessionException>(() => ChromeBook.LoadAsync(file, Token));
            return;
        }

        var imported = await ChromeBook.LoadAsync(file, Token);
        Assert.Equal($"https://fictionzone.net/omniportal/fq/{book}", imported.Scan.NovelUrl);
        Assert.Equal($"{imported.Scan.NovelUrl}/9007199254740993001", imported.Scan.Chapters[0].Url);
        Assert.Equal($"{imported.Scan.NovelUrl}/{second}", imported.Scan.Chapters[1].Url);
    }

    [Theory]
    [InlineData("../outside", 2, 2, false)]
    [InlineData("book", 2, 3, false)]
    [InlineData("book", 2, 2, true)]
    [InlineData("book", 0, 0, false)]
    public async Task An_incomplete_or_unsafe_import_is_rejected(string slug, int count, int last, bool duplicate)
    {
        var file = Path.Combine(Harness.Scratch(), "bad.tocbook");
        await File.WriteAllTextAsync(file, Data(slug, count, last, duplicate), Token);
        await Assert.ThrowsAsync<SessionException>(() => ChromeBook.LoadAsync(file, Token));
    }
}
