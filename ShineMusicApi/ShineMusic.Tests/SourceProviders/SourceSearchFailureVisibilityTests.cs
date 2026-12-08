using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class SourceSearchFailureVisibilityTests
{
    [Fact]
    public async Task Explicit_search_reports_a_source_blocked_after_download_failures()
    {
        var calls = 0;
        var provider = new FakeV2Provider("p")
        {
            OnSearch = _ =>
            {
                calls++;
                return Task.FromResult<IReadOnlyList<MusicTrack>>([FrameworkFixtures.Track("p")]);
            },
        };
        var harness = new Harness(FrameworkFixtures.Options(), provider);
        harness.OpenCircuit("p");

        var response = await harness.SearchAsync("p");

        Assert.Empty(response.Results);
        var error = Assert.Single(response.ProviderErrors);
        Assert.Equal("p", error.Provider);
        Assert.Contains("暂时不可用", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
        Assert.Equal(5, harness.Health.Snapshot("p", true).TotalCalls);
    }

    [Fact]
    public async Task All_sources_search_keeps_healthy_results_and_explains_a_skipped_source()
    {
        var harness = new Harness(FrameworkFixtures.Options(), new FakeV2Provider("p"), new FakeV2Provider("q"));
        harness.OpenCircuit("p");

        var response = await harness.SearchAsync("all");

        Assert.Equal("q", Assert.Single(response.Results).Provider);
        Assert.Equal("p", Assert.Single(response.ProviderErrors).Provider);
    }

    [Fact]
    public async Task Aggregator_retains_structured_unavailability_for_an_explicit_source()
    {
        var harness = new Harness(FrameworkFixtures.Options(), new FakeV2Provider("p"));
        harness.OpenCircuit("p");

        var response = await harness.Aggregator.SearchAsync("晴天", ["P"]);

        var outcome = Assert.Single(response.Outcomes);
        Assert.Equal("p", outcome.ProviderName);
        Assert.Equal(ProviderOrchestrator.ErrorNotAvailable, outcome.ErrorCode);
        Assert.Empty(outcome.Results);
    }

    [Fact]
    public async Task A_successful_search_with_no_matches_remains_an_empty_success()
    {
        var provider = new FakeV2Provider("p")
        {
            OnSearch = _ => Task.FromResult<IReadOnlyList<MusicTrack>>([]),
        };
        var harness = new Harness(FrameworkFixtures.Options(), provider);

        var response = await harness.SearchAsync("p");

        Assert.Empty(response.Results);
        Assert.Empty(response.ProviderErrors);
    }

    [Fact]
    public async Task A_config_disabled_source_is_not_reported_twice_or_added_to_all_sources()
    {
        var harness = new Harness(FrameworkFixtures.Options(), new FakeV2Provider("p", configEnabled: false));

        var explicitResponse = await harness.SearchAsync("p");
        var allResponse = await harness.SearchAsync("all");

        Assert.Single(explicitResponse.ProviderErrors);
        Assert.Empty(allResponse.Results);
        Assert.Empty(allResponse.ProviderErrors);
        Assert.Equal(0, harness.Health.Snapshot("p", false).TotalCalls);
    }

    private sealed class Harness
    {
        private readonly SourceDownloadOptions _options;
        private readonly ProviderAccessService _access;

        internal Harness(SourceDownloadOptions options, params FakeV2Provider[] providers)
        {
            _options = options;
            var (registry, health, orchestrator) = FrameworkFixtures.Build(options, providers);
            Health = health;
            _access = new ProviderAccessService(registry, orchestrator, health, [], NullLogger<ProviderAccessService>.Instance);
            Aggregator = new SearchAggregator(orchestrator, registry, []);
        }

        internal ProviderHealthTracker Health { get; }
        internal SearchAggregator Aggregator { get; }

        internal void OpenCircuit(string provider)
        {
            for (var attempt = 0; attempt < 5; attempt++)
                _access.RecordDownloadFailure(provider, "source_unavailable", TimeSpan.Zero);
            Assert.Equal(ProviderCircuitState.Open, Health.Snapshot(provider, true).CircuitState);
        }

        internal async Task<SourceSearchResponse> SearchAsync(string provider)
        {
            var controller = new SourceDownloadController
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
            var result = await controller.Search("晴天", provider, 1, "title", Aggregator, Options.Create(_options), _access, default);
            Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
            return Assert.IsType<SourceSearchResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        }
    }
}
