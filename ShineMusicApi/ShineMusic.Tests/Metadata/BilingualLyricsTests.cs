using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.Lyrics;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class BilingualLyricsTests
{
    private const string Original = "[00:10.000]Hello there\n[00:20.000]Stay with me";
    private const string Chinese = "[00:10.000]你好\n[00:20.000]留在我身边";
    private static readonly LyricsQuery Query = new("Song", ["Singer"], null, 60000, null, null, "netease", "123");
    private static readonly IOptions<LyricsOptions> OptionsValue = Options.Create(new LyricsOptions());

    [Fact]
    public async Task NeteaseReturnsIndependentChineseTranslation()
    {
        var provider = Netease(Chinese);
        var result = await provider.FetchAsync(Query with { Diagnostics = [] }, default);
        Assert.Equal(Original, result?.Content);
        Assert.Equal(Chinese, result?.TranslatedContent);
        Assert.Equal("netease", result?.TranslationSource);
        Assert.Equal("123", result?.TranslationProviderId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[00:10]暂无翻译")]
    [InlineData("[00:10]No translation")]
    [InlineData("[99:00]你好")]
    [InlineData("[00:bad]你好")]
    [InlineData("[00:15]你好")]
    [InlineData("[00:10]你好\n留在我身边")]
    public async Task UnusableTranslationDoesNotDiscardOriginal(string? translation)
    {
        var result = await Netease(translation).FetchAsync(Query with { Diagnostics = [] }, default);
        Assert.Equal(Original, result?.Content);
        Assert.Null(result?.TranslatedContent);
        Assert.Null(result?.TranslationSource);
    }

    [Fact]
    public async Task EmbeddedOriginalIsPreservedAndTranslationUsesItsTiming()
    {
        const string retained = "[offset:200]\n[00:10.100]HELLO, THERE!\n[00:20.100]Stay with me";
        var resolver = Resolver([Netease(Chinese)]);
        var result = await resolver.ResolveAsync(Query with { EmbeddedLyrics = retained, Diagnostics = [] }, default);
        Assert.Equal(retained, result?.Content);
        Assert.Equal("embedded", result?.Source);
        Assert.Equal("[00:10.300]你好\n[00:20.300]留在我身边", result?.TranslatedContent);
    }

    [Fact]
    public async Task SidecarOriginalCanReceivePlatformTranslation()
    {
        var directory = Path.Combine(Path.GetTempPath(), "shine-bilingual-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var audioPath = Path.Combine(directory, "song.mp3");
        var sidecarPath = Path.Combine(directory, "song.lrc");
        try
        {
            await File.WriteAllTextAsync(sidecarPath, Original);
            var result = await Resolver([Netease(Chinese)]).ResolveAsync(Query with { SourcePath = audioPath, Diagnostics = [] }, default);
            Assert.Equal("sidecar", result?.Source);
            Assert.Equal(Original, result?.Content);
            Assert.Equal(Chinese, result?.TranslatedContent);
        }
        finally
        {
            File.Delete(sidecarPath);
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData("[00:10]Different lyrics\n[00:20]Stay with me", "translation_original_mismatch")]
    [InlineData("[00:15]Hello there\n[00:25]Stay with me", "translation_original_timeline_mismatch")]
    [InlineData("[00:bad]Hello there\n[00:20]Stay with me", "translation_original_invalid")]
    public async Task DifferentOriginalCannotAcquireTranslation(string retained, string reason)
    {
        var query = Query with { EmbeddedLyrics = retained, Diagnostics = [] };
        var result = await Resolver([Netease(Chinese)]).ResolveAsync(query, default);
        Assert.Equal(retained, result?.Content);
        Assert.Null(result?.TranslatedContent);
        Assert.Contains(query.Diagnostics, diagnostic => diagnostic.Reason == reason);
    }

    [Fact]
    public async Task FirstOriginalHitContinuesOnlyToTranslationCapableProviders()
    {
        var original = new Stub("original", false, (_, _) => Task.FromResult<LyricsMatch?>(new(Original, "original", .9, "first")));
        var skipped = new Stub("unused", false, (_, _) => throw new InvalidOperationException("No additional original lookup is needed."));
        var translated = new Stub("translated", true, (_, _) => Task.FromResult<LyricsMatch?>(new(Original, "translated", .8, "second")
        {
            TranslatedContent = Chinese
        }));
        var options = Options.Create(new LyricsOptions { ExternalSources = ["original", "unused", "translated"] });
        var result = await Resolver([original, skipped, translated], options).ResolveAsync(Query with { SourceProvider = null, Diagnostics = [] }, default);
        Assert.Equal("original", result?.Source);
        Assert.Equal("first", result?.ProviderId);
        Assert.Equal(Chinese, result?.TranslatedContent);
        Assert.Equal("translated", result?.TranslationSource);
        Assert.Equal("second", result?.TranslationProviderId);
        Assert.Equal(0, skipped.Calls);
        Assert.Equal(1, translated.Calls);
    }

    [Fact]
    public async Task DisabledExternalLookupPreservesLocalWithoutCallingProviders()
    {
        var provider = new Stub("netease", true, (_, _) => throw new InvalidOperationException("Network lookup is disabled."));
        var resolver = Resolver([provider], Options.Create(new LyricsOptions { AutoFetchEnabled = false }));
        var result = await resolver.ResolveAsync(Query with { EmbeddedLyrics = Original, Diagnostics = [] }, default);
        Assert.Equal(Original, result?.Content);
        Assert.Null(result?.TranslatedContent);
        Assert.Equal(0, provider.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TranslationProviderFailureKeepsOriginal(bool timeout)
    {
        var provider = new Stub("netease", true, (_, _) => timeout
            ? Task.FromException<LyricsMatch?>(new OperationCanceledException())
            : Task.FromException<LyricsMatch?>(new HttpRequestException("unavailable")));
        var query = Query with { EmbeddedLyrics = Original, Diagnostics = [] };
        var result = await Resolver([provider]).ResolveAsync(query, default);
        Assert.Equal(Original, result?.Content);
        Assert.Null(result?.TranslatedContent);
        Assert.Contains(query.Diagnostics, diagnostic => diagnostic.Reason == (timeout ? "source_timeout" : "source_unavailable"));
    }

    [Fact]
    public async Task CallerCancellationDuringTranslationStillPropagates()
    {
        using var cancellation = new CancellationTokenSource();
        var provider = new Stub("netease", true, (_, token) =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult<LyricsMatch?>(null);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolver([provider])
            .ResolveAsync(Query with { EmbeddedLyrics = Original, Diagnostics = [] }, cancellation.Token));
    }

    [Fact]
    public async Task TranslationMayCoverSubsetOfOriginalLines()
    {
        var result = await Netease("[00:20.100]留在我身边").FetchAsync(Query with { Diagnostics = [] }, default);
        Assert.Equal("[00:20.000]留在我身边", result?.TranslatedContent);
    }

    [Fact]
    public async Task TranslationOffsetsAreResolvedBeforePairing()
    {
        var result = await Netease("[offset:500]\n[00:09.500]你好\n[00:19.500]留在我身边")
            .FetchAsync(Query with { Diagnostics = [] }, default);
        Assert.Equal(Chinese, result?.TranslatedContent);
    }

    [Fact]
    public async Task LastOffsetTagControlsTranslationTimingJustLikeContentValidation()
    {
        var result = await Netease("[offset:0]\n[offset:500]\n[00:09.500]你好\n[00:19.500]留在我身边")
            .FetchAsync(Query with { Diagnostics = [] }, default);
        Assert.Equal(Chinese, result?.TranslatedContent);
    }

    [Fact]
    public async Task PlainPlatformTranslationIsKeptForIndependentReading()
    {
        var query = Query with { Diagnostics = [] };
        var result = await Netease("[ar:译者]\n你好\n留在我身边").FetchAsync(query, default);
        Assert.Equal(Original, result?.Content);
        Assert.Equal("你好\n留在我身边", result?.TranslatedContent);
        Assert.Equal("netease", result?.TranslationSource);
        Assert.Contains(query.Diagnostics, diagnostic => diagnostic.Reason == "translation_plain_text");
    }

    [Fact]
    public async Task UntimedRetainedOriginalReceivesStandaloneTranslationWithoutInventedTimestamps()
    {
        var result = await Resolver([Netease(Chinese)]).ResolveAsync(Query with
        {
            EmbeddedLyrics = "Hello there\nStay with me",
            Diagnostics = []
        }, default);
        Assert.Equal("Hello there\nStay with me", result?.Content);
        Assert.Equal("你好\n留在我身边", result?.TranslatedContent);
    }

    [Fact]
    public async Task PlainPlatformOriginalDoesNotGiveTranslationAFabricatedTimeAxis()
    {
        var provider = new Stub("netease", true, (_, _) => Task.FromResult<LyricsMatch?>(new("Hello there\nStay with me", "netease", 1, "123")
        {
            TranslatedContent = Chinese
        }));
        var result = await Resolver([provider]).ResolveAsync(Query with { Diagnostics = [] }, default);
        Assert.Equal("你好\n留在我身边", result?.TranslatedContent);
    }

    [Fact]
    public async Task PlainTranslationCannotAttachToDifferentRetainedOriginal()
    {
        var result = await Resolver([Netease("你好\n留在我身边")]).ResolveAsync(Query with
        {
            EmbeddedLyrics = "Another song\nStay with me",
            Diagnostics = []
        }, default);
        Assert.Equal("Another song\nStay with me", result?.Content);
        Assert.Null(result?.TranslatedContent);
    }

    [Fact]
    public async Task MultipleOriginalLinesAtSameTimeFormOneTranslationNode()
    {
        const string original = "[00:10]Hello\n[00:10]World\n[00:20]Stay";
        const string translated = "[00:10]你好世界\n[00:20]留下";
        var result = await Netease(translated, original).FetchAsync(Query with { Diagnostics = [] }, default);
        Assert.Equal(original, result?.Content);
        Assert.Equal("[00:10.000]你好世界\n[00:20.000]留下", result?.TranslatedContent);
    }

    [Fact]
    public async Task MultipleTranslatedLinesAtSameTimeAreAllPreserved()
    {
        const string translated = "[00:10]你好\n[00:10]朋友\n[00:20]留在我身边";
        var result = await Netease(translated).FetchAsync(Query with { Diagnostics = [] }, default);
        Assert.Equal("[00:10.000]你好\n[00:10.000]朋友\n[00:20.000]留在我身边", result?.TranslatedContent);
    }

    [Fact]
    public async Task GroupedOriginalAndTranslatedLinesKeepTrustedLocalOffset()
    {
        const string original = "[00:10]Hello\n[00:10]World\n[00:20]Stay";
        const string translated = "[00:10]你好\n[00:10]世界\n[00:20]留下";
        var retained = "[offset:200]\n" + original;
        var result = await Resolver([Netease(translated, original)]).ResolveAsync(Query with
        {
            EmbeddedLyrics = retained, Diagnostics = []
        }, default);
        Assert.Equal(retained, result?.Content);
        Assert.Equal("[00:10.200]你好\n[00:10.200]世界\n[00:20.200]留下", result?.TranslatedContent);
    }

    [Fact]
    public async Task EquidistantDistinctOriginalNodesRemainAmbiguous()
    {
        const string original = "[00:10.000]Hello\n[00:10.400]World\n[00:20]Stay";
        var query = Query with { Diagnostics = [] };
        var result = await Netease("[00:10.200]你好世界\n[00:20]留下", original).FetchAsync(query, default);
        Assert.Equal(original, result?.Content);
        Assert.Null(result?.TranslatedContent);
        Assert.Contains(query.Diagnostics, diagnostic => diagnostic.Reason == "translation_timeline_mismatch");
    }

    [Fact]
    public async Task TranslationCannotCollapseOriginalNodesThatHaveDifferentRetainedTiming()
    {
        const string platform = "[00:10]Hello\n[00:10]World\n[00:20]Stay";
        const string retained = "[00:10]Hello\n[00:10.100]World\n[00:20]Stay";
        var query = Query with { EmbeddedLyrics = retained, Diagnostics = [] };
        var result = await Resolver([Netease("[00:10]你好世界\n[00:20]留下", platform)]).ResolveAsync(query, default);
        Assert.Equal(retained, result?.Content);
        Assert.Null(result?.TranslatedContent);
        Assert.Contains(query.Diagnostics, diagnostic => diagnostic.Reason == "translation_original_timeline_mismatch");
    }

    private static NeteaseLyricsProvider Netease(string? translation, string original = Original) => new(new Factory(translation, original), OptionsValue);
    private static LyricsResolver Resolver(IEnumerable<IExternalLyricsProvider> providers, IOptions<LyricsOptions>? options = null) =>
        new(options ?? OptionsValue, providers, NullLogger<LyricsResolver>.Instance);

    private sealed class Stub(string source, bool supportsTranslation, Func<LyricsQuery, CancellationToken, Task<LyricsMatch?>> fetch) : IExternalLyricsProvider
    {
        public string Source => source;
        public bool SupportsTranslation => supportsTranslation;
        public int Calls { get; private set; }
        public Task<LyricsMatch?> FetchAsync(LyricsQuery query, CancellationToken cancellationToken)
        {
            Calls++;
            return fetch(query, cancellationToken);
        }
    }

    private sealed class Factory(string? translation, string original) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(translation, original));
    }
    private sealed class Handler(string? translation, string original) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { code = 200, lrc = new { lyric = original }, tlyric = new { lyric = translation } }), Encoding.UTF8, "application/json")
            });
    }
}
