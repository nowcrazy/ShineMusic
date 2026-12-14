using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service.Messaging;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Tests.SourceProviders;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
[Trait("Category", "SourceDownloadAcceptance")]
public sealed class IndependentDownloadRoleAcceptanceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Download_only_provider_without_legacy_instance_reaches_validated_import(bool writesFile, bool crossSpace)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Legacy.Clear();
        f.SearchProviders.Clear();
        var originId = crossSpace ? "a123" : "track-1";
        var destinationId = crossSpace ? "b789" : "track-1";
        var download = new DownloadOnly(writesFile, crossSpace ? "catalogue-b" : "catalogue");
        var metadata = new MetadataOnly(crossSpace ? "catalogue-b" : "catalogue");
        var search = new SearchOnly("search", crossSpace ? "catalogue-a" : "catalogue", originId);
        f.IndependentProviders.Add(download);
        f.IndependentProviders.Add(metadata);
        f.IndependentProviders.Add(search);
        SearchOnly? targetSearch = null;
        if (crossSpace)
        {
            targetSearch = new SearchOnly("target-search", "catalogue-b", destinationId, 270000);
            f.IndependentProviders.Add(targetSearch);
        }

        var aggregator = f.Aggregator();
        var found = Assert.Single((await aggregator.SearchAsync("晴天", [search.ProviderName], cancellationToken: default)).AllResults);
        var selected = new SourceSearchItemDto(found.Provider, found.ProviderTrackId, found.Title,
            found.Artists, found.AlbumTitle, found.DurationMs, [], null, null, null, found.Quality, found.IsLosslessAvailable);
        Assert.Equal(search.ProviderName, selected.Provider);
        var service = new SourceDownloadService(f.Db, [], f.Bus, f.Access(), aggregator);
        var created = await service.CreateTasksAsync(new(selected.Provider, [originId],
            new Dictionary<string, SourceSearchItemDto> { [originId] = selected }), Guid.NewGuid(), default);
        var task = Assert.Single(created.Created);
        // Force the job itself to consult the separate metadata role, beyond creation-time enrichment.
        task.ReleaseYear = null;
        await f.Db.Updateable(task).ExecuteCommandAsync();
        await f.Job().ProcessAsync(task.Id, default);

        var completed = f.Reload(task.Id);
        Assert.True(completed.Status == ExternalDownloadTaskStatuses.ImportQueued,
            $"{completed.Status}: {completed.ErrorCode} {completed.ErrorMessage}");
        Assert.Equal(download.ProviderName, completed.SourceProvider);
        Assert.Equal(destinationId, completed.ProviderTrackId);
        Assert.Equal(destinationId, Assert.Single(download.ReceivedIds));
        Assert.Equal(found.Title, completed.ExpectedTitle);
        Assert.Equal(found.DurationMs, completed.ExpectedDurationMs);
        Assert.Equal(found.AlbumTitle, completed.ExpectedAlbumTitle);
        Assert.Equal(found.Artists, System.Text.Json.JsonSerializer.Deserialize<string[]>(completed.ExpectedArtistsJson!));
        Assert.Equal(2003, completed.ReleaseYear);
        var item = Assert.Single(f.Db.Queryable<LibraryImportItem>().ToList());
        Assert.Equal(item.Id, completed.ImportItemId);
        Assert.Equal(4096, new FileInfo(Path.Combine(f.Root, item.SourceStorageKey)).Length);
        Assert.Contains(f.Bus.Messages, message => message.Queue == QueueNames.Imports && message.Id == item.Id);
        Assert.Equal(1, download.Calls);
        Assert.Equal(1, search.Calls);
        if (crossSpace)
        {
            Assert.True(targetSearch!.Calls > 0);
            Assert.DoesNotContain(originId, metadata.ReceivedIds);
        }
        Assert.True(metadata.Calls > 0);
        Assert.Equal(writesFile ? 0 : 1, f.Http.Requests.Count);
    }

    private abstract class Role(string idNamespace) : IMusicProvider
    {
        public abstract string ProviderName { get; }
        public string TrackIdNamespace => idNamespace;
        public bool IsConfigEnabled => true;
        public string? ConfigDisabledReason => null;
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => FrameworkFixtures.AllCapabilities();
        public int Calls { get; protected set; }
    }

    private sealed class MetadataOnly(string idNamespace) : Role(idNamespace), IMusicMetadataProvider
    {
        public List<string> ReceivedIds { get; } = [];
        public override string ProviderName => "metadata";
        public Task<MusicTrack?> GetTrackAsync(string id, CancellationToken cancellationToken = default)
        {
            Calls++;
            ReceivedIds.Add(id);
            return Task.FromResult<MusicTrack?>(FrameworkFixtures.Track(ProviderName) with
                { ProviderTrackId = id, ReleaseYear = 2003 });
        }
    }

    private sealed class SearchOnly(string name, string idNamespace, string id, long duration = 269000)
        : Role(idNamespace), IMusicSearchProvider
    {
        public override string ProviderName => name;
        public Task<IReadOnlyList<MusicTrack>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
        {
            Calls++;
            var track = FrameworkFixtures.Track(ProviderName);
            return Task.FromResult<IReadOnlyList<MusicTrack>>([track with
                { ProviderTrackId = id, Identity = track.Identity with { DurationMs = duration } }]);
        }
    }

    private sealed class DownloadOnly(bool writesFile, string idNamespace) : Role(idNamespace), IMusicDownloadProvider
    {
        public List<string> ReceivedIds { get; } = [];
        public override string ProviderName => "download";
        public async Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            ReceivedIds.Add(request.ProviderTrackId);
            var path = writesFile ? Path.Combine(request.OutputDirectory, request.FileBaseName + ".flac") : null;
            if (path is not null)
                await File.WriteAllBytesAsync(path, new byte[4096], cancellationToken);
            return new DownloadResult
            {
                Stage = writesFile ? DownloadStage.Downloaded : DownloadStage.Resolved,
                ProviderName = ProviderName,
                ProviderTrackId = request.ProviderTrackId,
                DownloadUrl = writesFile ? null : "https://example.test/independent.flac",
                FilePath = path,
                Format = AudioFormat.Flac,
                Quality = AudioQualityLevel.Lossless,
            };
        }
    }
}
