using System.Runtime.CompilerServices;
using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using ShineMusic.Tests.SourceProviders;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class SourceDownloadDiagnosticsAcceptanceTests
{
    [Theory]
    [InlineData("http")]
    [InlineData("io")]
    public async Task Download_exceptions_report_download_stage_and_are_not_internal_errors(string error)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Http.Respond = _ => throw (error == "http" ? (Exception)new HttpRequestException("test transport failure")
            : new IOException("test stream failure"));
        var task = f.Seed();
        task.AutoRetryCount = 3;
        f.Db.Updateable(task).ExecuteCommand();

        await f.Job().ProcessAsync(task.Id, default);

        var failed = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, failed.Status);
        // The public task code summarizes exhaustion across providers; each attempt must retain
        // its actual transport failure rather than being flattened into source_unavailable/internal_error.
        Assert.Equal(ErrorCodes.SourceUnavailable, failed.ErrorCode);
        using var errors = JsonDocument.Parse(failed.AttemptErrorsJson!);
        var attempt = errors.RootElement[0];
        Assert.Equal(ErrorCodes.SourceDownloadFailed, attempt.GetProperty("ErrorCode").GetString());
        Assert.Equal("download_exception", attempt.GetProperty("ReasonCode").GetString());
        Assert.Equal("download", attempt.GetProperty("Stage").GetString());
        Assert.Equal(1, attempt.GetProperty("Diagnostics").GetProperty("DownloadErrors").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolution_exception_keeps_its_phase_even_after_an_earlier_audio_rejection(bool afterRejectedAudio)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Legacy.Clear();
        f.Legacy.Add(new ResolutionFailureProvider(afterRejectedAudio));
        f.Media.Probe = _ => ScriptedMedia.Flac(11000);
        var task = f.Seed();
        task.AutoRetryCount = 3;
        f.Db.Updateable(task).ExecuteCommand();

        await f.Job().ProcessAsync(task.Id, default);

        var failed = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, failed.Status);
        Assert.Equal(ErrorCodes.SourceUnavailable, failed.ErrorCode);
        using var errors = JsonDocument.Parse(failed.AttemptErrorsJson!);
        var attempt = errors.RootElement[0];
        Assert.Equal(ErrorCodes.SourceDownloadFailed, attempt.GetProperty("ErrorCode").GetString());
        Assert.Equal("resolution_exception", attempt.GetProperty("ReasonCode").GetString());
        Assert.Equal("resolve", attempt.GetProperty("Stage").GetString());
        Assert.Equal(1, attempt.GetProperty("Diagnostics").GetProperty("ResolutionErrors").GetInt32());
        Assert.Equal(afterRejectedAudio ? 1 : 0,
            attempt.GetProperty("Diagnostics").GetProperty("AudioRejectedCandidates").GetInt32());
    }

    [Theory]
    [InlineData("晴天 (Live)", "叶惠美")]
    [InlineData("晴天", "另一专辑 (Deluxe)")]
    public async Task Historical_task_keeps_original_identity_when_fallback_detail_disagrees(string detailTitle, string detailAlbum)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        f.Legacy.Add(new LadderProvider("migu") { OnGetTrack = _ =>
            Task.FromResult<SourceSearchResult?>(FrameworkFixtures.Result("migu") with
                { Title = detailTitle, AlbumTitle = detailAlbum, CoverUrl = null }) });
        f.SearchProviders.Add(new FakeV2Provider("migu"));
        var task = f.Seed();

        await f.Job().ProcessAsync(task.Id, default);

        var queued = f.Reload(task.Id);
        Assert.Equal("晴天", queued.ExpectedTitle);
        Assert.Equal("[\"周杰伦\"]", queued.ExpectedArtistsJson);
        Assert.Equal(269000, queued.ExpectedDurationMs);
        Assert.Equal("叶惠美", queued.ExpectedAlbumTitle);
        Assert.Equal("晴天", queued.Title);
        Assert.Equal("叶惠美", queued.AlbumTitle);
        Assert.Equal("migu", queued.SourceProvider);
        Assert.Equal(ExternalDownloadTaskStatuses.Queued, queued.Status);
    }

    [Fact]
    public async Task Self_downloaded_preview_also_records_actual_audio_validation_stage()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Legacy.Clear();
        f.Legacy.Add(new FileProvider());
        f.Media.Probe = _ => ScriptedMedia.Flac(11000);
        var task = f.Seed();
        await f.Job().ProcessAsync(task.Id, default);
        using var errors = JsonDocument.Parse(f.Reload(task.Id).AttemptErrorsJson!);
        var attempt = errors.RootElement[0];
        Assert.Equal("preview_fragment", attempt.GetProperty("ReasonCode").GetString());
        Assert.Equal("audio_validation", attempt.GetProperty("Stage").GetString());
        Assert.Equal(1, attempt.GetProperty("Diagnostics").GetProperty("DownloadAttempts").GetInt32());
        Assert.Equal(1, attempt.GetProperty("Diagnostics").GetProperty("AudioRejectedCandidates").GetInt32());
    }

    [Theory]
    [InlineData("empty", "resolution_no_candidates", "resolve")]
    [InlineData("quality", "quality_policy_filtered", "candidate_filter")]
    [InlineData("preview", "preview_fragment", "audio_validation")]
    public async Task Failure_records_the_actual_stage_instead_of_assuming_preview(string scenario, string reason, string stage)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = scenario switch
        {
            "empty" => [],
            "quality" => [LadderProvider.Candidate("low", false, 128)],
            _ => [LadderProvider.Candidate("preview", true, 935)]
        };
        if (scenario == "preview") f.Media.Probe = _ => ScriptedMedia.Flac(11000);
        var task = f.Seed();
        await f.Job().ProcessAsync(task.Id, default);
        var failed = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, failed.Status);
        Assert.Equal("source_unavailable", failed.ErrorCode);
        using var json = JsonDocument.Parse(failed.AttemptErrorsJson!);
        var attempt = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal(reason, attempt.GetProperty("ReasonCode").GetString());
        Assert.Equal(stage, attempt.GetProperty("Stage").GetString());
        Assert.Equal(scenario == "preview" ? 1 : 0, attempt.GetProperty("Diagnostics").GetProperty("DownloadAttempts").GetInt32());
        if (scenario != "preview")
        {
            Assert.Empty(f.Http.Requests);
            Assert.DoesNotContain("试听", failed.ErrorMessage!);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exhausted_source_discovers_enabled_fallback_once_and_reuses_the_same_task(bool downloadEnabled)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        f.Legacy.Add(new LadderProvider("migu"));
        f.Options.ProviderFramework.Providers["migu"] = new() { DownloadEnabled = downloadEnabled };
        var calls = 0;
        f.SearchProviders.Add(new FakeV2Provider("migu") { OnSearch = _ =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>([
                FrameworkFixtures.Track("migu"), FrameworkFixtures.Track("migu"),
                FrameworkFixtures.Track("migu", "晴天 (Live)")]);
        }});
        var task = f.Seed();
        await f.Job().ProcessAsync(task.Id, default);
        var queued = f.Reload(task.Id);
        Assert.Equal(downloadEnabled ? 1 : 0, calls);
        Assert.Equal(1, f.Db.Queryable<ExternalDownloadTask>().Count());
        if (downloadEnabled)
        {
            Assert.Equal(ExternalDownloadTaskStatuses.Queued, queued.Status);
            Assert.Equal("migu", queued.SourceProvider);
            Assert.Equal(1, queued.AttemptIndex);
            await f.Job().ProcessAsync(task.Id, default);
            Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, f.Reload(task.Id).Status);
            Assert.Equal(1, calls);
        }
        else Assert.Equal(ExternalDownloadTaskStatuses.Failed, queued.Status);
        using var errors = JsonDocument.Parse(f.Reload(task.Id).AttemptErrorsJson!);
        Assert.True(errors.RootElement[0].GetProperty("FallbackDiscoveryAttempted").GetBoolean());
    }

    [Fact]
    public async Task Failed_fallback_and_recovered_attempt_cannot_repeat_discovery()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        f.Legacy.Add(new LadderProvider("migu") { Candidates = [] });
        var calls = 0;
        f.SearchProviders.Add(new FakeV2Provider("migu") { OnSearch = _ =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>([FrameworkFixtures.Track("migu")]);
        }});
        var task = f.Seed();
        await f.Job().ProcessAsync(task.Id, default);
        await f.Job().ProcessAsync(task.Id, default);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, f.Reload(task.Id).Status);
        // Model a duplicate/recovered queued execution without resetting its durable diagnostics.
        f.Db.Updateable<ExternalDownloadTask>().SetColumns(row => row.Status == ExternalDownloadTaskStatuses.Queued)
            .Where(row => row.Id == task.Id).ExecuteCommand();
        await f.Job().ProcessAsync(task.Id, default);
        Assert.Equal(1, calls);
        Assert.Equal(1, f.Db.Queryable<ExternalDownloadTask>().Count());
    }

    [Fact]
    public async Task Interrupted_started_discovery_is_not_repeated_when_the_same_candidate_is_recovered()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        f.Legacy.Add(new LadderProvider("migu"));
        var calls = 0;
        f.SearchProviders.Add(new FakeV2Provider("migu") { OnSearch = _ =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>([FrameworkFixtures.Track("migu")]);
        }});
        var task = f.Seed();
        task.AttemptErrorsJson = "[{\"Provider\":\"qq\",\"AttemptIndex\":0,\"ErrorCode\":\"source_unavailable\",\"Message\":\"resolve failed\",\"FallbackDiscoveryAttempted\":true,\"FallbackDiscoveryOutcome\":\"started\"}]";
        f.Db.Updateable(task).ExecuteCommand();
        await f.Job().ProcessAsync(task.Id, default);
        var failed = f.Reload(task.Id);
        Assert.Equal(0, calls);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, failed.Status);
        using var errors = JsonDocument.Parse(failed.AttemptErrorsJson!);
        Assert.True(errors.RootElement[0].GetProperty("FallbackDiscoveryAttempted").GetBoolean());
        Assert.Equal("started", errors.RootElement[0].GetProperty("FallbackDiscoveryOutcome").GetString());
    }

    [Fact]
    public async Task Successful_primary_does_not_discover_fallbacks()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Legacy.Add(new LadderProvider("migu"));
        f.SearchProviders.Add(new FakeV2Provider("migu") { OnSearch = _ => throw new InvalidOperationException("Must remain deferred.") });
        var task = f.Seed();
        await f.Job().ProcessAsync(task.Id, default);
        Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, f.Reload(task.Id).Status);
        Assert.Null(f.Reload(task.Id).AttemptErrorsJson);
    }

    [Fact]
    public async Task Losing_lease_during_discovery_cannot_switch_the_new_owners_task()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        f.Legacy.Add(new LadderProvider("migu"));
        ExternalDownloadTask? task = null;
        var newAttempt = Guid.NewGuid();
        f.SearchProviders.Add(new FakeV2Provider("migu") { OnSearch = _ =>
        {
            f.Db.Updateable<ExternalDownloadTask>().SetColumns(row => new ExternalDownloadTask
                { WorkerId = "new-owner", AttemptId = newAttempt, LeaseUntilUtc = DateTime.UtcNow.AddMinutes(2) })
                .Where(row => row.Id == task!.Id).ExecuteCommand();
            return Task.FromResult<IReadOnlyList<MusicTrack>>([FrameworkFixtures.Track("migu")]);
        }});
        task = f.Seed();
        await f.Job().ProcessAsync(task.Id, default);
        var owned = f.Reload(task.Id);
        Assert.Equal(newAttempt, owned.AttemptId);
        Assert.Equal("new-owner", owned.WorkerId);
        Assert.Equal("qq", owned.SourceProvider);
        Assert.Equal(ExternalDownloadTaskStatuses.Downloading, owned.Status);
        Assert.Null(owned.CandidateProvidersJson);
        Assert.Equal(0, f.Db.Queryable<LibraryImportItem>().Count());
        Assert.Equal(0, f.Db.Queryable<MessageOutboxEntry>().Count());
    }

    [Fact]
    public async Task Discovery_has_a_hard_budget_even_when_aggregator_ignores_cancellation()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        f.Legacy.Add(new LadderProvider("migu"));
        f.SearchProviders.Add(new FakeV2Provider("migu"));
        var never = new TaskCompletionSource<AggregateSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aggregator = new SearchOverride(f.Aggregator(), (_, _) => never.Task);
        var task = f.Seed();
        await f.Job(aggregator).ProcessAsync(task.Id, default).WaitAsync(TimeSpan.FromSeconds(20));
        var failed = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, failed.Status);
        using var errors = JsonDocument.Parse(failed.AttemptErrorsJson!);
        Assert.Equal("search_budget_exhausted", errors.RootElement[0].GetProperty("FallbackDiscoveryOutcome").GetString());
    }

    [Fact]
    public async Task Returned_fallback_candidates_are_durable_before_optional_metadata_lookup()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        ExternalDownloadTask? task = null;
        var observed = false;
        f.Legacy.Add(new LadderProvider("migu") { OnGetTrack = _ =>
        {
            var durable = f.Reload(task!.Id);
            using var candidates = JsonDocument.Parse(durable.CandidateProvidersJson!);
            using var errors = JsonDocument.Parse(durable.AttemptErrorsJson!);
            Assert.Equal(2, candidates.RootElement.GetArrayLength());
            Assert.Equal("matched", errors.RootElement[0].GetProperty("FallbackDiscoveryOutcome").GetString());
            observed = true;
            return Task.FromResult<SourceSearchResult?>(FrameworkFixtures.Result("migu"));
        }});
        f.SearchProviders.Add(new FakeV2Provider("migu"));
        task = f.Seed();
        await f.Job().ProcessAsync(task.Id, default);
        Assert.True(observed);
        Assert.Equal(ExternalDownloadTaskStatuses.Queued, f.Reload(task.Id).Status);
    }

    [Fact]
    public async Task Discovery_prefers_high_priority_providers_before_capping_providers_and_candidates()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        foreach (var index in Enumerable.Range(0, 7))
        {
            var name = "alternative" + index;
            f.Options.ProviderFramework.Providers[name] = new() { Priority = index * 10 };
            f.Legacy.Add(new LadderProvider(name));
            f.SearchProviders.Add(new FakeV2Provider(name));
        }
        var calls = 0;
        var aggregator = new SearchOverride(f.Aggregator(), (names, limit) =>
        {
            calls++;
            Assert.NotNull(names);
            Assert.Equal(new[] { "alternative6", "alternative5", "alternative4", "alternative3", "alternative2" }, names);
            Assert.Equal(10, limit);
            return Task.FromResult(new AggregateSearchResult(names.Select(name => new ProviderSearchOutcome(name,
                Enumerable.Range(0, 30).Select(index => FrameworkFixtures.Result(name) with { ProviderTrackId = "id-" + index }).ToArray(),
                null, null, f.Legacy.Single(provider => provider.Provider == name))).ToArray()));
        });
        var task = f.Seed();
        await f.Job(aggregator).ProcessAsync(task.Id, default);
        using var candidates = JsonDocument.Parse(f.Reload(task.Id).CandidateProvidersJson!);
        Assert.Equal(20, candidates.RootElement.GetArrayLength());
        Assert.Equal(1, calls);
        Assert.Equal(1, f.Db.Queryable<ExternalDownloadTask>().Count());
    }

    private sealed class SearchOverride(ISearchAggregator inner,
        Func<IReadOnlyCollection<string>?, int, Task<AggregateSearchResult>> search) : ISearchAggregator
    {
        public IReadOnlyList<ProviderDescriptor> Providers => inner.Providers;
        public IMusicSourceProvider? FindLegacyProvider(string name) => inner.FindLegacyProvider(name);
        public Task<AggregateSearchResult> SearchAsync(string keyword, IReadOnlyCollection<string>? providerNames = null,
            int maxResultsPerProvider = 50, CancellationToken cancellationToken = default) => search(providerNames, maxResultsPerProvider);
    }

    private sealed class ResolutionFailureProvider(bool afterRejectedAudio) : IMusicSourceProvider, ILazySourceDownloadProvider
    {
        public string Provider => "qq";
        public bool IsEnabled => true;
        public string? DisabledReason => null;
        public Task<SourceSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(Array.Empty<SourceSearchResult>());
        public Task<SourceSearchResult?> GetTrackAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult<SourceSearchResult?>(FrameworkFixtures.Result(Provider) with { CoverUrl = null });
        public Task<SourceDownloadInfo> ResolveDownloadAsync(string id, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Lazy downloader must not resolve eagerly.");
        public Task<SourceDownloadInfo?> RefreshDownloadAsync(string id, SourceDownloadInfo previous, CancellationToken cancellationToken) =>
            Task.FromResult<SourceDownloadInfo?>(null);
        public async IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyAsync(string id,
            IReadOnlyList<AudioQualityLevel> qualityChain, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            if (afterRejectedAudio) yield return LadderProvider.Candidate("preview", true, 935);
            throw new HttpRequestException("test resolver failure");
        }
    }

    private sealed class FileProvider : IMusicSourceProvider, ISourceFileDownloader
    {
        public string Provider => "qq";
        public bool IsEnabled => true;
        public string? DisabledReason => null;
        public Task<SourceSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(Array.Empty<SourceSearchResult>());
        public Task<SourceSearchResult?> GetTrackAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult<SourceSearchResult?>(FrameworkFixtures.Result(Provider) with { CoverUrl = null });
        public Task<SourceDownloadInfo> ResolveDownloadAsync(string id, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Self downloader must not resolve a URL.");
        public async Task<SourceFileDownload> DownloadToFileAsync(string id, string directory, string name, CancellationToken cancellationToken)
        {
            var path = Path.Combine(directory, name + ".flac");
            await File.WriteAllBytesAsync(path, new byte[4096], cancellationToken);
            return new(path, "flac", SourceQualities.Lossless);
        }
    }
}
