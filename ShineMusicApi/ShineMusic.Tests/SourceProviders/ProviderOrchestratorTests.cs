// 职责：V2.0 Phase 1 调度骨架的「故障隔离 + 超时预算」测试（提案 §10.1 第一轮验收标准的前两项）。
// 单源失败不影响其他源、单源超时不拖垮整体搜索——这里用真实 Task / 计时器验证，不用 mock 时间。

using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class ProviderOrchestratorTests
{
    private static DownloadRequest Request() =>
        new("track-1", AudioQualityLevel.Lossless, Path.GetTempPath(), "v2-test");

    [Fact]
    public async Task One_provider_exception_does_not_affect_the_others()
    {
        var broken = new FakeV2Provider("broken")
        {
            OnSearch = _ => throw new InvalidOperationException("boom"),
        };
        var (_, health, orchestrator) = FrameworkFixtures.Build(
            FrameworkFixtures.Options(),
            new FakeV2Provider("first"), broken, new FakeV2Provider("last"));

        var results = await orchestrator.SearchAsync("周杰伦 晴天");

        Assert.Equal(3, results.Count);
        Assert.Equal(new[] { "first", "broken", "last" }, results.Select(item => item.ProviderName).ToArray());
        Assert.Equal(2, results.Count(item => item.Success));
        var failure = results.Single(item => !item.Success);
        Assert.Equal("broken", failure.ProviderName);
        Assert.Equal(ProviderOrchestrator.ErrorProviderFailed, failure.ErrorCode);
        Assert.Equal("boom", failure.ErrorMessage);
        Assert.Equal(ProviderStatus.Degraded, health.Snapshot("broken", true).Status);
        Assert.Equal(1, health.Snapshot("broken", true).TotalFailures);
        Assert.Equal(ProviderStatus.Available, health.Snapshot("first", true).Status);
    }

    [Fact]
    public async Task Uncooperative_provider_timeout_does_not_delay_other_providers()
    {
        // 不配合取消，也不靠固定延时自行完成：只有测试清理时才释放源任务。
        var hangingCompletion = new TaskCompletionSource<IReadOnlyList<MusicTrack>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var hanging = new FakeV2Provider("hanging") { OnSearch = _ => hangingCompletion.Task };
        var (_, health, orchestrator) = FrameworkFixtures.Build(
            FrameworkFixtures.Options(configure =>
                configure.ProviderFramework.Search.TotalBudgetSeconds = 30),
            new FakeV2Provider("fast"), hanging);

        try
        {
            // 独立看门狗只防止回归挂死；断言的是未完成源已被隔离，而非繁忙机器的墙钟速度。
            var results = await orchestrator.SearchAsync("晴天").WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(hangingCompletion.Task.IsCompleted,
                "搜索必须在不配合取消的源完成之前返回。");
            Assert.True(results.Single(item => item.ProviderName == "fast").Success);
            var timeout = results.Single(item => item.ProviderName == "hanging");
            Assert.False(timeout.Success);
            Assert.Equal(ProviderOrchestrator.ErrorProviderTimeout, timeout.ErrorCode);
            Assert.Equal(ProviderOrchestrator.ErrorProviderTimeout, health.Snapshot("hanging", true).LastErrorCode);
        }
        finally
        {
            hangingCompletion.TrySetResult([]);
        }
    }

    [Fact]
    public async Task Total_budget_caps_slow_providers_and_keeps_completed_results()
    {
        var options = FrameworkFixtures.Options(configure =>
        {
            configure.ProviderFramework.Search.TotalBudgetSeconds = 1;
            configure.ProviderFramework.Search.ProviderTimeoutSeconds = 5;
        });
        var slowCompletion = new TaskCompletionSource<IReadOnlyList<MusicTrack>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new FakeV2Provider("slow") { OnSearch = _ => slowCompletion.Task };
        var (_, health, orchestrator) = FrameworkFixtures.Build(
            options, new FakeV2Provider("fast"), slow);

        try
        {
            // 预算必须隔离尚未完成的源；看门狗只防回归挂死，不断言繁忙机器的墙钟速度。
            var results = await orchestrator.SearchAsync("晴天").WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(slowCompletion.Task.IsCompleted,
                "总预算耗尽后必须在慢源完成之前返回。");
            Assert.True(results.Single(item => item.ProviderName == "fast").Success);
            var exhausted = results.Single(item => item.ProviderName == "slow");
            Assert.False(exhausted.Success);
            Assert.Equal(ProviderOrchestrator.ErrorBudgetExhausted, exhausted.ErrorCode);
            Assert.Equal(0, health.Snapshot("slow", true).TotalFailures);
        }
        finally
        {
            slowCompletion.TrySetResult([]);
        }
    }

    [Fact]
    public async Task MaxConcurrentProviders_limits_parallelism()
    {
        var options = FrameworkFixtures.Options(configure =>
            configure.ProviderFramework.Search.MaxConcurrentProviders = 2);
        var sync = new object();
        var current = 0;
        var peak = 0;
        var providers = Enumerable.Range(0, 4).Select(index => new FakeV2Provider($"p{index}")
        {
            OnSearch = async token =>
            {
                lock (sync)
                {
                    current++;
                    peak = Math.Max(peak, current);
                }
                await Task.Delay(60, token);
                lock (sync)
                {
                    current--;
                }
                return new[] { FrameworkFixtures.Track($"p{index}") };
            },
        }).ToArray();
        var (_, _, orchestrator) = FrameworkFixtures.Build(options, providers.Cast<IMusicProvider>().ToArray());

        var results = await orchestrator.SearchAsync("晴天");

        Assert.Equal(4, results.Count);
        Assert.All(results, item => Assert.True(item.Success));
        Assert.Equal(2, peak);
    }

    [Fact]
    public async Task Config_disabled_provider_is_never_invoked()
    {
        var disabled = new FakeV2Provider("off", configEnabled: false)
        {
            OnSearch = _ => throw new InvalidOperationException("must not be called"),
        };
        var (_, _, orchestrator) = FrameworkFixtures.Build(
            FrameworkFixtures.Options(), disabled, new FakeV2Provider("on"));

        var results = await orchestrator.SearchAsync("晴天");

        Assert.Single(results);
        Assert.Equal("on", results[0].ProviderName);
        Assert.True(results[0].Success);
    }

    [Fact]
    public async Task InvokeAsync_returns_structured_failure_for_unknown_or_disabled_provider()
    {
        var (_, _, orchestrator) = FrameworkFixtures.Build(
            FrameworkFixtures.Options(), new FakeV2Provider("on"));

        var result = await orchestrator.InvokeAsync<IMusicSearchProvider, IReadOnlyList<MusicTrack>>(
            "missing", (provider, token) => provider.SearchAsync("晴天", token));

        Assert.False(result.Success);
        Assert.Equal(ProviderOrchestrator.ErrorNotAvailable, result.ErrorCode);
    }

    [Fact]
    public async Task Null_provider_result_is_converged_instead_of_reported_as_success()
    {
        var provider = new FakeV2Provider("p")
        {
            OnSearch = _ => Task.FromResult<IReadOnlyList<MusicTrack>>(null!),
        };
        var (_, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), provider);

        var result = await orchestrator.InvokeAsync<IMusicSearchProvider, IReadOnlyList<MusicTrack>>(
            "p", (instance, token) => instance.SearchAsync("晴天", token));

        Assert.False(result.Success);
        Assert.Equal(ProviderOrchestrator.ErrorEmptyResult, result.ErrorCode);
        Assert.Equal(1, health.Snapshot("p", true).TotalFailures);
    }

    [Fact]
    public async Task DownloadAsync_separates_call_success_from_business_failure()
    {
        var provider = new FakeV2Provider("p")
        {
            OnDownload = _ => Task.FromResult(
                DownloadResult.Failed("p", "track-1", "quality_not_met", "128K 不允许自动入库")),
        };
        var (_, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), provider);

        var result = await orchestrator.DownloadAsync("p", Request());

        Assert.True(result.Success, "调用本身成功（异常已收敛），不应伪装成调用失败");
        Assert.NotNull(result.Value);
        Assert.False(result.Value.Success, "平台明确回报资源不可用");
        Assert.Equal("quality_not_met", result.Value.ErrorCode);
        Assert.Equal(1, health.Snapshot("p", true).TotalFailures);
    }

    [Fact]
    public async Task External_cancellation_is_not_counted_as_a_provider_failure()
    {
        var provider = new FakeV2Provider("p")
        {
            OnSearch = async token =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                return [FrameworkFixtures.Track("p")];
            },
        };
        var (_, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), provider);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await orchestrator.InvokeAsync<IMusicSearchProvider, IReadOnlyList<MusicTrack>>(
            "p", (instance, token) => instance.SearchAsync("晴天", token),
            cancellationToken: cancellation.Token);

        Assert.False(result.Success);
        Assert.Equal(ProviderOrchestrator.ErrorCancelled, result.ErrorCode);
        Assert.Equal(0, health.Snapshot("p", true).TotalFailures);
    }
}
