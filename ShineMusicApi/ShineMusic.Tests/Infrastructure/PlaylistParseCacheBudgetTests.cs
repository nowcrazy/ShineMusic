using System.Collections;
using System.Reflection;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class PlaylistParseCacheBudgetTests
{
    [Fact]
    public void Per_user_eviction_does_not_consume_another_users_budget()
    {
        using var clock = new ManualClock();
        using var cache = new PlaylistParseCache(clock, 10, 2, 100, 100);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        cache.Set(second, "other", "test", Playlist());
        cache.Set(first, "one", "test", Playlist());
        cache.Set(first, "two", "test", Playlist());
        cache.Set(first, "three", "test", Playlist());

        Assert.False(cache.TryGet(first, "one", out _, out _));
        Assert.True(cache.TryGet(first, "two", out _, out _));
        Assert.True(cache.TryGet(first, "three", out _, out _));
        Assert.True(cache.TryGet(second, "other", out _, out _));
        Assert.False(cache.TryGet(second, "three", out _, out _));
    }

    [Fact]
    public void Global_entry_and_track_budgets_evict_oldest_snapshots()
    {
        using var clock = new ManualClock();
        using var cache = new PlaylistParseCache(clock, 3, 3, 5, 5);
        var user = Guid.NewGuid();
        cache.Set(user, "one", "test", Playlist(2));
        cache.Set(user, "two", "test", Playlist(2));
        cache.Set(user, "three", "test", Playlist(2));
        Assert.False(cache.TryGet(user, "one", out _, out _));
        Assert.True(cache.TryGet(user, "two", out _, out _));
        Assert.True(cache.TryGet(user, "three", out _, out _));

        cache.Set(Guid.NewGuid(), "four", "test", Playlist(0));
        cache.Set(Guid.NewGuid(), "five", "test", Playlist(0));
        Assert.False(cache.TryGet(user, "two", out _, out _));
        Assert.True(cache.TryGet(user, "three", out _, out _));
        Assert.Equal(3, RetainedCount(cache));
    }

    [Fact]
    public void Repeated_replacement_does_not_retain_old_snapshots_or_expire_the_latest_one()
    {
        using var clock = new ManualClock();
        using var cache = new PlaylistParseCache(clock, 10, 10, 100, 100);
        var user = Guid.NewGuid();
        cache.Set(user, " url ", "old", Playlist());
        clock.Advance(TimeSpan.FromMinutes(14));
        var latest = Playlist(3);
        for (var index = 0; index < 1_000; index++) cache.Set(user, "url", "latest", latest);
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(1, RetainedCount(cache));
        Assert.True(cache.TryGet(user, "url ", out var actual, out var platform));
        Assert.Same(latest, actual);
        Assert.Equal("latest", platform);
    }

    [Fact]
    public void Timer_releases_expired_snapshots_even_when_no_requests_arrive()
    {
        using var clock = new ManualClock();
        using var cache = new PlaylistParseCache(clock, 10, 10, 100, 100);
        cache.Set(Guid.NewGuid(), "url", "test", Playlist(4));
        Assert.Equal(1, RetainedCount(cache));

        clock.Advance(TimeSpan.FromMinutes(16));

        Assert.Equal(0, RetainedCount(cache));
    }

    [Fact]
    public void Expired_read_removes_the_snapshot_before_the_next_timer_tick()
    {
        using var clock = new ManualClock();
        using var cache = new PlaylistParseCache(clock, 10, 10, 100, 100);
        var user = Guid.NewGuid();
        cache.Set(user, "url", "test", Playlist());
        clock.Advance(TimeSpan.FromMinutes(16), fireTimer: false);

        Assert.False(cache.TryGet(user, "url", out _, out _));
        Assert.Equal(0, RetainedCount(cache));
    }

    [Fact]
    public async Task Concurrent_replacements_and_cleanup_keep_the_new_snapshot()
    {
        using var clock = new ManualClock();
        using var cache = new PlaylistParseCache(clock, 10, 10, 100, 100);
        var user = Guid.NewGuid();
        cache.Set(user, "url", "old", Playlist());
        clock.Advance(TimeSpan.FromMinutes(16), fireTimer: false);
        var latest = Playlist(2);

        await Task.WhenAll(Task.Run(() => clock.FireTimer()),
            Task.Run(() => cache.Set(user, "url", "new", latest)));

        Assert.True(cache.TryGet(user, "url", out var actual, out _));
        Assert.Same(latest, actual);
        Assert.Equal(1, RetainedCount(cache));
    }

    [Fact]
    public void Oversized_snapshot_is_not_retained_and_replacement_releases_old_value()
    {
        using var clock = new ManualClock();
        using var cache = new PlaylistParseCache(clock, 10, 10, 100, 3);
        var user = Guid.NewGuid();
        cache.Set(user, "url", "test", Playlist(2));
        cache.Set(user, "url", "test", Playlist(4));

        Assert.False(cache.TryGet(user, "url", out _, out _));
        Assert.Equal(0, RetainedCount(cache));
    }

    private static ParsedPlaylist Playlist(int tracks = 1) => new("test", null, null,
        Enumerable.Range(0, tracks).Select(index => new ParsedPlaylistTrack(index.ToString(System.Globalization.CultureInfo.InvariantCulture), [], null, null, null, null)).ToArray());

    private static int RetainedCount(PlaylistParseCache cache) =>
        ((IDictionary)typeof(PlaylistParseCache).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!).Count;

    private sealed class ManualClock : TimeProvider, IDisposable
    {
        private DateTimeOffset _now = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        private ManualTimer? _timer;
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timer = new ManualTimer(callback, state);
        public void Advance(TimeSpan interval, bool fireTimer = true)
        {
            _now += interval;
            if (fireTimer) FireTimer();
        }
        public void FireTimer() => _timer?.Fire();
        public void Dispose() => _timer?.Dispose();

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;
            public void Fire() { if (!_disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
