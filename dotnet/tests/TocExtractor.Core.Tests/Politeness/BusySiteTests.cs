using TocExtractor.Core.Politeness;

namespace TocExtractor.Core.Tests.Politeness;

/// <summary>A site that said it is busy: every reader pauses together, and the pace slows, then eases.</summary>
public sealed class BusySiteTests
{
    private static readonly Uri Site = new("https://example.com/ch/1");
    private static readonly Uri Elsewhere = new("https://other.example/ch/1");

    private static (RateLimiter Limiter, FakeClock Clock) Build(double minSeconds = 1)
    {
        var clock = new FakeClock();
        return (new RateLimiter(TimeSpan.FromSeconds(minSeconds), clock.Read, clock.SleepAsync), clock);
    }

    [Fact]
    public async Task The_next_page_from_a_busy_site_waits_out_the_pause()
    {
        var (limiter, clock) = Build();
        await limiter.AcquireAsync(Site, TestContext.Current.CancellationToken);

        limiter.Busy(Site, TimeSpan.FromSeconds(6));
        var waited = await limiter.AcquireAsync(Site, TestContext.Current.CancellationToken);

        Assert.Equal(TimeSpan.FromSeconds(6), waited);
        Assert.Equal(TimeSpan.FromSeconds(6), clock.Now);
    }

    [Fact]
    public async Task A_busy_site_does_not_slow_another_site()
    {
        var (limiter, _) = Build();
        limiter.Busy(Site, TimeSpan.FromSeconds(60));

        Assert.Equal(TimeSpan.Zero, await limiter.AcquireAsync(Elsewhere, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task After_the_pause_pages_come_at_the_slowed_pace()
    {
        var (limiter, clock) = Build(minSeconds: 1);
        var pace = limiter.Busy(Site, TimeSpan.FromSeconds(6));
        await limiter.AcquireAsync(Site, TestContext.Current.CancellationToken);
        var before = clock.Now;

        var waited = await limiter.AcquireAsync(Site, TestContext.Current.CancellationToken);

        Assert.Equal(RateLimiter.BusyPace, pace);
        Assert.Equal(RateLimiter.BusyPace, waited);
        Assert.Equal(before + RateLimiter.BusyPace, clock.Now);
    }

    [Fact]
    public void Refusals_inside_one_pause_slow_the_pace_once()
    {
        var (limiter, _) = Build();

        // Three chapters in flight all refused at the same moment.
        limiter.Busy(Site, TimeSpan.FromSeconds(6));
        limiter.Busy(Site, TimeSpan.FromSeconds(6));
        var pace = limiter.Busy(Site, TimeSpan.FromSeconds(6));

        Assert.Equal(RateLimiter.BusyPace, pace);
    }

    [Fact]
    public async Task A_refusal_after_the_pause_doubles_the_pace_up_to_the_cap()
    {
        var (limiter, _) = Build();
        var paces = new List<TimeSpan>();
        for (var spell = 0; spell < 6; spell++)
        {
            paces.Add(limiter.Busy(Site, TimeSpan.FromSeconds(6)));
            await limiter.AcquireAsync(Site, TestContext.Current.CancellationToken);
        }

        Assert.Equal([3, 6, 12, 15, 15, 15], paces.Select(p => p.TotalSeconds));
    }

    [Fact]
    public void A_refusal_inside_the_pause_extends_it()
    {
        var (limiter, _) = Build();
        limiter.Busy(Site, TimeSpan.FromSeconds(6));
        limiter.Busy(Site, TimeSpan.FromSeconds(20));

        Assert.Equal(RateLimiter.BusyPace, limiter.BusyPaceFor(Site));
    }

    [Fact]
    public async Task Pages_that_come_through_ease_the_pace_back_to_normal()
    {
        var (limiter, _) = Build();
        limiter.Busy(Site, TimeSpan.Zero);
        await limiter.AcquireAsync(Site, TestContext.Current.CancellationToken);
        limiter.Busy(Site, TimeSpan.Zero); // 6s

        for (var i = 0; i < RateLimiter.CalmPagesToEase - 1; i++)
        {
            limiter.Calm(Site);
        }

        Assert.Equal(TimeSpan.FromSeconds(6), limiter.BusyPaceFor(Site));

        limiter.Calm(Site);
        Assert.Equal(TimeSpan.FromSeconds(3), limiter.BusyPaceFor(Site));

        for (var i = 0; i < RateLimiter.CalmPagesToEase; i++)
        {
            limiter.Calm(Site);
        }

        Assert.Null(limiter.BusyPaceFor(Site));
    }

    [Fact]
    public void A_refusal_resets_the_count_of_calm_pages()
    {
        var (limiter, _) = Build();
        limiter.Busy(Site, TimeSpan.FromSeconds(60));
        for (var i = 0; i < RateLimiter.CalmPagesToEase - 1; i++)
        {
            limiter.Calm(Site);
        }

        limiter.Busy(Site, TimeSpan.FromSeconds(60));
        limiter.Calm(Site);

        Assert.Equal(RateLimiter.BusyPace, limiter.BusyPaceFor(Site));
    }

    [Fact]
    public void Calm_on_a_site_that_was_never_busy_does_nothing()
    {
        var (limiter, _) = Build();
        limiter.Calm(Site);

        Assert.Null(limiter.BusyPaceFor(Site));
    }

    [Fact]
    public void A_slower_pace_the_person_chose_is_kept_over_the_busy_pace()
    {
        var (limiter, _) = Build(minSeconds: 10);

        Assert.Equal(TimeSpan.FromSeconds(10), limiter.Busy(Site, TimeSpan.FromSeconds(6)));
    }
}
