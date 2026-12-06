using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class AudioResolverEndpointHealthTests
{
    [Fact]
    public void Closed_circuit_allows_multiple_outstanding_leases()
    {
        var health = Create(new ManualClock());
        using var first = Acquire(health);
        using var second = Acquire(health);
        using var third = Acquire(health);

        second.Succeed();
        first.Succeed();
        third.Succeed();
    }

    [Fact]
    public void Configured_threshold_opens_and_success_resets_consecutive_failures()
    {
        var clock = new ManualClock();
        var health = Create(clock);
        Fail(health);
        Fail(health);
        using (var success = Acquire(health))
            success.Succeed();

        Fail(health);
        Fail(health);
        using (var last = Acquire(health))
            last.Fail();

        AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
    }

    [Fact]
    public void Default_options_use_five_failures_and_sixty_seconds_of_recovery()
    {
        var clock = new ManualClock();
        var health = new AudioResolverEndpointHealth(Options.Create(new SourceDownloadOptions()), clock);
        for (var i = 0; i < 5; i++)
            Fail(health);

        AssertDenied(health, clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(60));
        using var probe = Acquire(health);
        probe.Fail();
        AssertDenied(health, clock.GetUtcNow().AddSeconds(120));
    }

    [Fact]
    public void Open_circuit_denies_until_the_exact_cooldown_deadline()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 1);
        Fail(health);
        var deadline = clock.GetUtcNow().AddSeconds(10);

        clock.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
        AssertDenied(health, deadline);
        clock.Advance(TimeSpan.FromTicks(1));
        using var probe = Acquire(health);
        AssertDenied(health, null);
        probe.Succeed();
        using var recovered = Acquire(health);
    }

    [Fact]
    public async Task Expiry_allows_one_shared_half_open_probe_across_concurrent_callers()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 1);
        Fail(health);
        clock.Advance(TimeSpan.FromSeconds(10));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(bool Acquired, AudioResolverEndpointHealth.Lease? Lease, DateTimeOffset? RetryAt)> Attempt()
        {
            await start.Task;
            var acquired = health.TryAcquire("resolver-one", out var lease, out var retryAt);
            return (acquired, lease, retryAt);
        }

        var tasks = Enumerable.Range(0, 32).Select(_ => Attempt()).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(tasks);
        var winner = Assert.Single(results, result => result.Acquired);
        using var probe = Assert.IsType<AudioResolverEndpointHealth.Lease>(winner.Lease);
        Assert.Null(winner.RetryAt);
        Assert.All(results.Where(result => !result.Acquired), result =>
        {
            Assert.Null(result.Lease);
            Assert.Null(result.RetryAt);
        });

        // A running probe owns exclusivity even when more time passes than the maximum cooldown.
        clock.Advance(TimeSpan.FromDays(1));
        AssertDenied(health, null);
        probe.Succeed();
        using var first = Acquire(health);
        using var second = Acquire(health);
    }

    [Fact]
    public async Task Concurrent_closed_failures_are_counted_without_lost_updates()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 32);
        var leases = Enumerable.Range(0, 32).Select(_ => Acquire(health)).ToArray();
        try
        {
            await Task.WhenAll(leases.Select(lease => Task.Run(() => lease.Fail())));
            AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
        }
    }

    [Fact]
    public void Failed_probes_use_capped_exponential_cooldown_and_success_resets_it()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 1);
        Fail(health);
        clock.Advance(TimeSpan.FromSeconds(10));

        foreach (var seconds in new[] { 20, 25, 25 })
        {
            using var probe = Acquire(health);
            probe.Fail();
            AssertDenied(health, clock.GetUtcNow().AddSeconds(seconds));
            clock.Advance(TimeSpan.FromSeconds(seconds));
        }

        using (var successfulProbe = Acquire(health))
            successfulProbe.Succeed();
        Fail(health);
        AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
    }

    [Fact]
    public void Future_retry_after_opens_below_threshold_and_is_not_shortened_by_local_cap()
    {
        var clock = new ManualClock();
        var health = Create(clock);
        var serverDeadline = clock.GetUtcNow().AddDays(2).ToOffset(TimeSpan.FromHours(8));
        Fail(health, retryAtUtc: serverDeadline);

        AssertDenied(health, serverDeadline.ToUniversalTime());
        Assert.False(health.TryAcquire("resolver-one", out _, out var retryAt));
        Assert.Equal(TimeSpan.Zero, retryAt!.Value.Offset);
        clock.Advance(TimeSpan.FromDays(2) - TimeSpan.FromTicks(1));
        AssertDenied(health, serverDeadline.ToUniversalTime());
        clock.Advance(TimeSpan.FromTicks(1));
        using var probe = Acquire(health);
    }

    [Fact]
    public void Short_retry_after_preserves_the_longer_local_cooldown()
    {
        var clock = new ManualClock();
        var health = Create(clock);
        Fail(health, retryAtUtc: clock.GetUtcNow().AddSeconds(1));

        AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void Expired_retry_after_does_not_open_below_threshold(int seconds)
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 2);
        Fail(health, retryAtUtc: clock.GetUtcNow().AddSeconds(seconds));
        using var second = Acquire(health);
        second.Fail();

        AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
    }

    [Fact]
    public void Probe_retry_after_is_a_minimum_and_does_not_inflate_later_local_backoff()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 1);
        Fail(health);
        clock.Advance(TimeSpan.FromSeconds(10));
        var serverDeadline = clock.GetUtcNow().AddHours(1);
        using (var probe = Acquire(health))
            probe.Fail(serverDeadline);

        AssertDenied(health, serverDeadline);
        clock.Advance(TimeSpan.FromHours(1));
        using var nextProbe = Acquire(health);
        nextProbe.Fail();
        AssertDenied(health, clock.GetUtcNow().AddSeconds(25));
    }

    [Fact]
    public void Independent_endpoints_have_independent_circuits_and_ids_ignore_case()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 1);
        Fail(health, "resolver-one");
        AssertDenied(health, clock.GetUtcNow().AddSeconds(10), "RESOLVER-ONE");
        using var independent = Acquire(health, "resolver-two");
        independent.Succeed();
        clock.Advance(TimeSpan.FromSeconds(10));
        using var firstProbe = Acquire(health, "RESOLVER-ONE");
        Fail(health, "resolver-two");
        firstProbe.Succeed();

        using var firstRecovered = Acquire(health, "resolver-one");
        AssertDenied(health, clock.GetUtcNow().AddSeconds(10), "resolver-two");
    }

    [Fact]
    public void Caller_cancellation_disposes_closed_lease_without_counting_or_resetting_failures()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 2);
        Fail(health);
        using (var canceled = Acquire(health))
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Assert.Throws<OperationCanceledException>(() => cancel.Token.ThrowIfCancellationRequested());
        }

        using var last = Acquire(health);
        last.Fail();
        AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
    }

    [Fact]
    public void Disposing_unfinished_probe_reopens_and_releases_the_next_probe_after_cooldown()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 1);
        Fail(health);
        clock.Advance(TimeSpan.FromSeconds(10));
        using var abandoned = Acquire(health);
        abandoned.Dispose();
        abandoned.Dispose();
        abandoned.Succeed();
        abandoned.Fail(clock.GetUtcNow().AddDays(1));

        AssertDenied(health, clock.GetUtcNow().AddSeconds(20));
        clock.Advance(TimeSpan.FromSeconds(20));
        using var nextProbe = Acquire(health);
        AssertDenied(health, null);
        nextProbe.Succeed();
        abandoned.Succeed();
        using var recovered = Acquire(health);
    }

    [Fact]
    public void Lease_records_only_its_first_failure()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 2);
        using var first = Acquire(health);
        first.Fail();
        first.Fail();
        first.Dispose();
        first.Succeed();
        Fail(health);

        AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
    }

    [Fact]
    public void Success_followed_by_failure_or_disposal_keeps_the_success_outcome()
    {
        var health = Create(new ManualClock(), threshold: 1);
        using var first = Acquire(health);
        first.Succeed();
        first.Fail(DateTimeOffset.MaxValue);
        first.Dispose();

        using var next = Acquire(health);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Old_closed_outcomes_without_server_delay_cannot_change_an_open_deadline(bool succeeds)
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 1);
        using var old = Acquire(health);
        Fail(health);
        if (succeeds)
            old.Succeed();
        else
            old.Fail();

        AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(10));
        using var probe = Acquire(health);
    }

    [Fact]
    public void Concurrent_outage_responses_preserve_the_longest_server_deadline()
    {
        var clock = new ManualClock();
        var health = Create(clock);
        using var first = Acquire(health);
        using var second = Acquire(health);
        var deadline = clock.GetUtcNow().AddSeconds(300);
        first.Fail(clock.GetUtcNow().AddSeconds(90));
        second.Fail(deadline);
        clock.Advance(TimeSpan.FromSeconds(90));
        AssertDenied(health, deadline);
        clock.Advance(TimeSpan.FromSeconds(210));
        using var probe = Acquire(health);
        AssertDenied(health, null);
        probe.Succeed();
        using var recovered = Acquire(health);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Old_closed_outcomes_cannot_complete_or_replace_the_current_probe(bool succeeds)
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 1);
        using var old = Acquire(health);
        Fail(health);
        clock.Advance(TimeSpan.FromSeconds(10));
        using var probe = Acquire(health);
        if (succeeds)
            old.Succeed();
        else
            old.Fail(clock.GetUtcNow().AddDays(1));

        AssertDenied(health, null);
        probe.Succeed();
        using var recovered = Acquire(health);
    }

    [Fact]
    public void Old_closed_outcomes_cannot_reset_or_increment_a_recovered_generations_failures()
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold: 2);
        using var oldSuccess = Acquire(health);
        using var oldFailure = Acquire(health);
        Fail(health);
        Fail(health);
        clock.Advance(TimeSpan.FromSeconds(10));
        using (var probe = Acquire(health))
            probe.Succeed();
        Fail(health);

        oldSuccess.Succeed();
        oldFailure.Fail(clock.GetUtcNow().AddDays(1));
        using var last = Acquire(health);
        last.Fail();
        AssertDenied(health, clock.GetUtcNow().AddSeconds(10));
    }

    [Theory]
    [InlineData(0, 0, 0, 1)]
    [InlineData(-5, -10, -20, 1)]
    [InlineData(1, 10, 2, 10)]
    public void Configuration_lower_bounds_match_provider_tracker(int threshold, int recovery, int maximum, int expectedSeconds)
    {
        var clock = new ManualClock();
        var health = Create(clock, threshold, recovery, maximum);
        Fail(health);
        AssertDenied(health, clock.GetUtcNow().AddSeconds(expectedSeconds));
        clock.Advance(TimeSpan.FromSeconds(expectedSeconds));
        using var probe = Acquire(health);
        probe.Fail();
        AssertDenied(health, clock.GetUtcNow().AddSeconds(expectedSeconds));
    }

    [Fact]
    public void Extreme_cooldowns_saturate_at_the_latest_representable_utc_deadline()
    {
        var clock = new ManualClock(DateTimeOffset.MaxValue.AddSeconds(-1));
        var health = Create(clock, threshold: 1, recoverySeconds: int.MaxValue, maxRecoverySeconds: int.MaxValue);
        Fail(health);

        AssertDenied(health, DateTimeOffset.MaxValue);
    }

    [Fact]
    public void Latest_representable_server_deadline_is_honored_without_overflow()
    {
        var clock = new ManualClock();
        var health = Create(clock);
        Fail(health, retryAtUtc: DateTimeOffset.MaxValue);

        AssertDenied(health, DateTimeOffset.MaxValue);
    }

    private static AudioResolverEndpointHealth Create(ManualClock clock, int threshold = 3, int recoverySeconds = 10, int maxRecoverySeconds = 25)
    {
        var options = new SourceDownloadOptions();
        options.ProviderFramework.HealthCheck.FailureThreshold = threshold;
        options.ProviderFramework.HealthCheck.RecoverySeconds = recoverySeconds;
        options.ProviderFramework.HealthCheck.MaxRecoverySeconds = maxRecoverySeconds;
        return new AudioResolverEndpointHealth(Options.Create(options), clock);
    }

    private static AudioResolverEndpointHealth.Lease Acquire(AudioResolverEndpointHealth health, string resolverId = "resolver-one")
    {
        Assert.True(health.TryAcquire(resolverId, out var lease, out var retryAt));
        Assert.NotNull(lease);
        Assert.Null(retryAt);
        return lease;
    }

    private static void Fail(AudioResolverEndpointHealth health, string resolverId = "resolver-one", DateTimeOffset? retryAtUtc = null)
    {
        using var lease = Acquire(health, resolverId);
        lease.Fail(retryAtUtc);
    }

    private static void AssertDenied(AudioResolverEndpointHealth health, DateTimeOffset? retryAtUtc, string resolverId = "resolver-one")
    {
        Assert.False(health.TryAcquire(resolverId, out var lease, out var actualRetryAt));
        Assert.Null(lease);
        Assert.Equal(retryAtUtc, actualRetryAt);
    }

    private sealed class ManualClock(DateTimeOffset? initialTime = null) : TimeProvider
    {
        private long _utcTicks = (initialTime ?? new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)).UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }
}
