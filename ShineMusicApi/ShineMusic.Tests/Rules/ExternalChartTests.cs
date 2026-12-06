using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using ShineMusic.Service.Charts;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class ExternalChartTests
{
    private const string Netease = """
        {"code":200,"result":{"trackCount":2,"updateTime":1733400000000,"tracks":[
        {"id":12,"name":"First","artists":[{"name":"Singer"}],"album":{"name":"Album","picUrl":"https://example.com/a.jpg"},"duration":180000},
        {"id":13,"name":"Second","artists":[{"name":"Singer"}],"album":{"name":"Album"},"duration":200000}]}}
        """;
    [Fact]
    public void Netease_preserves_original_order_source_ids_and_metadata()
    {
        var parsed = ExternalChartService.ParseNetease(Netease);
        Assert.Equal(new[] { 1, 2 }, parsed.Tracks.Select(row => row.Rank));
        Assert.Equal(new[] { "12", "13" }, parsed.Tracks.Select(row => row.SourceTrackId));
        Assert.All(parsed.Tracks, row => Assert.Null(row.Track));
        Assert.Equal(180000, parsed.Tracks[0].DurationMs);
        Assert.NotNull(parsed.UpdatedAt);
    }
    [Fact]
    public void Truncated_and_empty_snapshots_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => ExternalChartService.ParseNetease(Netease.Replace("\"trackCount\":2", "\"trackCount\":3")));
        Assert.Throws<InvalidOperationException>(() => ExternalChartService.ParseNetease("{\"code\":200,\"result\":{\"trackCount\":0,\"tracks\":[]}}"));
    }
    [Fact]
    public void Qq_joins_rank_metadata_by_id_instead_of_array_position()
    {
        var parsed = ExternalChartService.ParseQq("""
        {"code":0,"req_0":{"code":0,"data":{"data":{"totalNum":2,"updateTime":"2026-12-06","song":[{"rank":1,"songId":12},{"rank":2,"songId":13}]},
        "songInfoList":[{"id":13,"mid":"b","title":"Second","singer":[{"name":"Artist B"}],"album":{"name":"B","mid":"albumB"},"interval":200},
        {"id":12,"mid":"a","title":"First (Live)","singer":[{"name":"Artist A"}],"album":{"name":"A","mid":"albumA","pmid":"albumA_2"},"interval":180}]}}}
        """);
        Assert.Equal("First (Live)", parsed.Tracks[0].Title);
        Assert.Equal("a", parsed.Tracks[0].SourceTrackId);
        Assert.Equal(180000, parsed.Tracks[0].DurationMs);
        Assert.Contains("albumA_2", parsed.Tracks[0].ArtworkUrl);
        Assert.Equal("2026-12-06", parsed.UpdatedAt);
    }
    [Fact]
    public async Task Successful_snapshots_are_cached_and_failures_keep_old_ranks()
    {
        var handler = new Handler();
        var clock = new Clock();
        var service = new ExternalChartService(new Factory(handler), NullLogger<ExternalChartService>.Instance, clock);
        var first = await service.GetAsync("netease", default);
        Assert.Equal(3, handler.Calls);
        Assert.All(first.Items, item => Assert.Equal("ready", item.Status));
        await service.GetAsync("netease", default);
        Assert.Equal(3, handler.Calls);
        clock.Now = clock.Now.AddHours(1);
        handler.Fail = true;
        var stale = await service.GetAsync("netease", default);
        Assert.All(stale.Items, item => { Assert.True(item.Stale); Assert.Equal(2, item.Tracks.Count); Assert.Equal(first.Items[0].FetchedAt, item.FetchedAt); });
        await service.GetAsync("netease", default);
        Assert.Equal(6, handler.Calls);
    }
    [Fact]
    public async Task No_cached_snapshot_returns_unavailable_not_fake_songs()
    {
        var service = new ExternalChartService(new Factory(new Handler { Fail = true }), NullLogger<ExternalChartService>.Instance);
        var result = await service.GetAsync("qq", default);
        Assert.All(result.Items, chart => { Assert.Equal("unavailable", chart.Status); Assert.Null(chart.FetchedAt); Assert.Empty(chart.Tracks); });
        await Assert.ThrowsAsync<ArgumentException>(() => service.GetAsync("arbitrary", default));
    }

    [Fact]
    public void External_matches_reject_live_album_and_incomplete_artist_versions()
    {
        var entry = ExternalChartService.ParseNetease(Netease).Tracks[0];
        var track = new ShineMusic.Model.Contracts.TrackDto(Guid.NewGuid(), entry.Title,
            [new(Guid.NewGuid(), "Singer")], new(Guid.NewGuid(), "Album"), null, null, null, [], 180000, null, null);
        Assert.True(ExternalChartMatchGuard.IsSameRecording(entry, track));
        Assert.Equal(track, ExternalChartMatchGuard.SelectUnique(entry, [track]));
        Assert.Null(ExternalChartMatchGuard.SelectUnique(entry, [track, track with { Id = Guid.NewGuid() }]));
        Assert.Equal(track, ExternalChartMatchGuard.SelectUnique(entry, [track, track with { Id = Guid.NewGuid(), DurationMs = 181000 }]));
        Assert.False(ExternalChartMatchGuard.IsSameRecording(entry, track with { Album = new(Guid.NewGuid(), "Album Live") }));
        Assert.False(ExternalChartMatchGuard.IsSameRecording(entry, track with { Title = "First (Live)" }));
        Assert.False(ExternalChartMatchGuard.IsSameRecording(entry with { Artists = ["Singer", "Guest"] }, track));
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent(Netease) });
        }
    }
    private sealed class Factory(Handler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }
}
