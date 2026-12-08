using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Adapters;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

/// <summary>离线协议回归：仅通过公开 provider 接口和 HTTP 边界验证已授权的 Enhanced API 接入。</summary>
public sealed class NeteaseEnhancedProviderTests
{
    private const string Cookie = "MUSIC_U=api-only-secret; __csrf=quoted\"value";
    private const string SongJson = """
        {"id":123,"name":"晴天","ar":[{"name":"周杰伦"},{"name":"合唱艺人"}],"al":{"name":"叶惠美","picUrl":"https://images.example/cover.jpg"},"dt":269000,"h":{"br":320000},"m":{"br":192000},"l":{"br":128000},"sq":{"br":999000},"publishTime":1059696000000}
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_posts_escaped_keywords_and_maps_standard_song_metadata(bool withCookie)
    {
        const string query = "晴天\"},\"limit\":999,\"cookie\":\"injected\n&offset=999";
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/cloudsearch", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.Equal(query, body.GetProperty("keywords").GetString());
            Assert.Equal(7, body.GetProperty("limit").GetInt32());
            Assert.Equal(1, body.GetProperty("type").GetInt32());
            Assert.Equal(0, body.GetProperty("offset").GetInt32());
            if (withCookie)
                Assert.Equal(Cookie, body.GetProperty("cookie").GetString());
            else
                Assert.False(body.TryGetProperty("cookie", out _));
            Assert.Equal(20000, body.GetProperty("timeout").GetInt32());
            Assert.Equal(withCookie ? 6 : 5, body.EnumerateObject().Count());
            return Json("{\"code\":200,\"result\":{\"songs\":[" + SongJson + "]}}");
        });
        IMusicSourceProvider source = Create(factory, withCookie ? Cookie : string.Empty);

        var track = Assert.Single(await source.SearchAsync(query, 7, CancellationToken.None));

        Assert.Equal("netease", source.Provider);
        Assert.True(source.IsEnabled);
        Assert.Null(source.DisabledReason);
        AssertSong(track);
        Assert.Equal("netease-enhanced-api", NeteaseEnhancedSourceProvider.HttpClientName);
        Assert.Equal("/cloudsearch", Assert.Single(factory.RequestPaths));
    }

    [Theory]
    [InlineData("search")]
    [InlineData("detail")]
    [InlineData("resolve")]
    [InlineData("refresh")]
    [InlineData("playback")]
    public async Task Api_requests_bypass_body_blind_cache_for_changed_inputs_retries_and_accounts(string operation)
    {
        const string otherCookie = "MUSIC_U=other-api-only-secret";
        var originRequests = 0;
        using var factory = new TestHttpFactory(CacheByMethodAndUri(async (request, token) =>
        {
            var body = await ReadBodyAsync(request, token);
            var id = operation switch
            {
                "search" => body.GetProperty("keywords").GetString() == "晴天" ? "123" : "456",
                "detail" => body.GetProperty("ids").GetString()!,
                _ => body.GetProperty("id").GetString()!,
            };
            var account = body.GetProperty("cookie").GetString() == Cookie ? "first" : "other";
            var identity = $"{account}-{id}-{++originRequests}";
            var song = new { id, name = identity };
            var media = new { id, code = 200, url = $"https://media.example/{identity}.mp3", type = "mp3", br = 320000 };
            return Json(operation switch
            {
                "search" => JsonSerializer.Serialize(new { code = 200, result = new { songs = new[] { song } } }),
                "detail" => JsonSerializer.Serialize(new { code = 200, songs = new[] { song } }),
                "playback" => JsonSerializer.Serialize(new { code = 200, data = new[] { media } }),
                _ => JsonSerializer.Serialize(new { code = 200, data = media }),
            });
        }));
        var first = Create(factory);
        var other = Create(factory, otherCookie);

        await AssertResponseAsync(first, "123", "first-123-1");
        await AssertResponseAsync(first, "456", "first-456-2");
        await AssertResponseAsync(first, "123", "first-123-3");
        await AssertResponseAsync(other, "123", "other-123-4");

        Assert.Equal(4, originRequests);
        Assert.Equal(4, factory.RequestPaths.Count);
        if (operation is "resolve" or "refresh" or "playback")
            Assert.All(factory.RequestPaths, path => Assert.Equal(
                operation == "playback" ? "/song/url/v1" : "/song/download/url/v1", path));

        async Task AssertResponseAsync(IMusicSourceProvider source, string id, string identity)
        {
            if (operation is "resolve" or "refresh" or "playback")
            {
                var info = operation switch
                {
                    "playback" => await Assert.IsAssignableFrom<ISourcePlaybackProvider>(source)
                        .ResolvePlaybackAsync(id, CancellationToken.None),
                    "refresh" => await Assert.IsAssignableFrom<ILazySourceDownloadProvider>(source)
                        .RefreshDownloadAsync(id, PreviousDownloadInfo(id), CancellationToken.None),
                    _ => await source.ResolveDownloadAsync(id, CancellationToken.None),
                };
                Assert.NotNull(info);
                Assert.Equal($"https://media.example/{identity}.mp3", info.DownloadUrl);
                Assert.Equal(operation == "playback" ? $"netease:playback:{id}:exhigh" : $"netease:{id}:exhigh", info.ResourceId);
                Assert.True(info.UseIsolatedDownloadClient);
                return;
            }

            var track = operation == "search"
                ? Assert.Single(await source.SearchAsync(id == "123" ? "晴天" : "夜曲", 3, CancellationToken.None))
                : await source.GetTrackAsync(id, CancellationToken.None);
            Assert.NotNull(track);
            Assert.Equal(id, track.ProviderTrackId);
            Assert.Equal(identity, track.Title);
        }
    }

    [Fact]
    public async Task Detail_posts_ids_and_maps_the_requested_song()
    {
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/detail", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.Equal("123", body.GetProperty("ids").ToString());
            Assert.Equal(Cookie, body.GetProperty("cookie").GetString());
            return Json("{\"code\":200,\"songs\":[" + SongJson + "]}");
        });
        IMusicSourceProvider source = Create(factory);

        var track = await source.GetTrackAsync("123", CancellationToken.None);

        Assert.NotNull(track);
        AssertSong(track);
        Assert.Single(factory.RequestPaths);
    }

    [Theory]
    [InlineData("{\"code\":200,\"songs\":[]}")]
    [InlineData("{\"code\":200,\"songs\":[{\"id\":456,\"name\":\"另一首歌\",\"ar\":[],\"al\":{}}]}")]
    public async Task Detail_returns_null_when_the_requested_id_is_absent(string response)
    {
        using var factory = new TestHttpFactory((_, _) => Task.FromResult(Json(response)));
        IMusicSourceProvider source = Create(factory);

        Assert.Null(await source.GetTrackAsync("123", CancellationToken.None));
        Assert.Equal("/song/detail", Assert.Single(factory.RequestPaths));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"null\"")]
    public async Task Default_resolution_requests_320_and_isolates_media_download_credentials(string freeTrialInfo)
    {
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/download/url/v1", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.Equal("123", body.GetProperty("id").ToString());
            Assert.Equal("exhigh", body.GetProperty("level").GetString());
            Assert.False(body.TryGetProperty("unblock", out _));
            Assert.Equal(Cookie, body.GetProperty("cookie").GetString());
            Assert.Equal(4, body.EnumerateObject().Count());
            var response = Json(DownloadMediaJson(freeTrialInfo));
            response.Headers.TryAddWithoutValidation("Set-Cookie", "upstream-secret=must-not-forward");
            return response;
        });
        IMusicSourceProvider source = Create(factory);
        var before = DateTimeOffset.UtcNow;

        var info = await source.ResolveDownloadAsync("123", CancellationToken.None);

        var after = DateTimeOffset.UtcNow;
        Assert.Equal("https://media.example/song.mp3?sig=media-secret", info.DownloadUrl);
        Assert.Equal("mp3", info.Container);
        Assert.Equal(320, info.BitrateKbps);
        Assert.Equal(SourceQualities.High, info.Quality);
        Assert.False(info.IsLossless);
        Assert.True(info.UseIsolatedDownloadClient);
        var expiry = Assert.IsType<DateTimeOffset>(info.ExpiresAtUtc);
        Assert.InRange(expiry, before.AddSeconds(119), after.AddSeconds(121));
        Assert.DoesNotContain(info.RequestHeaders ?? new Dictionary<string, string>(), pair =>
            string.Equals(pair.Key, "Cookie", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pair.Key, "Authorization", StringComparison.OrdinalIgnoreCase));
        var serialized = JsonSerializer.Serialize(info);
        Assert.DoesNotContain("api-only-secret", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("upstream-secret", serialized, StringComparison.Ordinal);
        Assert.Equal("/song/download/url/v1", Assert.Single(factory.RequestPaths));
    }

    [Theory]
    [InlineData("{\"start\":0,\"end\":30000}")]
    [InlineData("{}")]
    [InlineData("\"preview\"")]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("[]")]
    public async Task Resolution_rejects_any_non_null_trial_marker(string freeTrialInfo)
    {
        using var factory = new TestHttpFactory((_, _) => Task.FromResult(Json(DownloadMediaJson(freeTrialInfo))));
        IMusicSourceProvider source = Create(factory);

        await Assert.ThrowsAsync<SourceUnavailableException>(() => source.ResolveDownloadAsync("123", CancellationToken.None));
        Assert.Equal("/song/download/url/v1", Assert.Single(factory.RequestPaths));
    }

    [Theory]
    [InlineData("{\"code\":200,\"data\":{\"id\":456,\"code\":200,\"url\":\"https://media.example/wrong.mp3\"}}")]
    [InlineData("{\"code\":200,\"data\":{\"id\":123,\"code\":404,\"url\":\"https://media.example/song.mp3\"}}")]
    [InlineData("{\"code\":200,\"data\":{\"id\":123,\"code\":-101,\"url\":null}}")]
    [InlineData("{\"code\":200,\"data\":{\"id\":123,\"code\":-200}}")]
    [InlineData("{\"code\":200,\"data\":{\"id\":123,\"code\":-101,\"url\":\"https://media.example/song.mp3\"}}")]
    [InlineData("{\"code\":200,\"data\":{\"id\":123,\"url\":\"https://media.example/song.mp3\"}}")]
    [InlineData("{\"code\":200,\"data\":{\"id\":123,\"code\":null,\"url\":\"https://media.example/song.mp3\"}}")]
    [InlineData("{\"code\":200,\"data\":{\"id\":123,\"code\":200,\"url\":\"\"}}")]
    [InlineData("{\"code\":200,\"data\":{\"id\":123,\"code\":200,\"url\":null}}")]
    [InlineData("{\"code\":200,\"data\":{}}")]
    public async Task Resolution_requires_success_codes_requested_id_and_nonempty_url(string response)
    {
        using var factory = new TestHttpFactory((_, _) => Task.FromResult(Json(response)));
        IMusicSourceProvider source = Create(factory);

        await Assert.ThrowsAsync<SourceUnavailableException>(() => source.ResolveDownloadAsync("123", CancellationToken.None));
        Assert.Equal("/song/download/url/v1", Assert.Single(factory.RequestPaths));
    }

    [Theory]
    [InlineData("resolve")]
    [InlineData("playback")]
    public async Task Resolution_rejects_the_other_protocols_data_shape(string operation)
    {
        using var factory = new TestHttpFactory((_, _) => Task.FromResult(Json(
            operation == "playback" ? DownloadMediaJson() : PlaybackMediaJson())));

        var error = await Assert.ThrowsAsync<AudioUrlResolutionException>(() =>
            InvokeAsync(Create(factory), operation, CancellationToken.None));

        Assert.Equal("resolver_invalid_response", error.ReasonCode);
        Assert.False(error.IsTransient);
        Assert.Equal(operation == "playback" ? "/song/url/v1" : "/song/download/url/v1", Assert.Single(factory.RequestPaths));
    }

    [Theory]
    [InlineData("resolve")]
    [InlineData("playback")]
    public async Task Resolution_rejects_consumable_trial_privileges_even_without_a_trial_marker(string operation)
    {
        using var factory = new TestHttpFactory((_, _) =>
        {
            var media = new
            {
                id = 123,
                code = 200,
                url = "https://media.example/trial.mp3",
                type = "mp3",
                br = 320000,
                freeTrialPrivilege = new { resConsumable = 1 },
            };
            return Task.FromResult(Json(operation == "playback"
                ? JsonSerializer.Serialize(new { code = 200, data = new[] { media } })
                : JsonSerializer.Serialize(new { code = 200, data = media })));
        });

        await Assert.ThrowsAsync<SourceUnavailableException>(() =>
            InvokeAsync(Create(factory), operation, CancellationToken.None));

        Assert.Equal(operation == "playback" ? 3 : 1, factory.RequestPaths.Count);
        Assert.All(factory.RequestPaths, path => Assert.Equal(
            operation == "playback" ? "/song/url/v1" : "/song/download/url/v1", path));
    }

    [Theory]
    [InlineData("mp3", 128000, SourceQualities.Standard, false)]
    [InlineData("mp3", 192000, SourceQualities.Standard, false)]
    [InlineData("flac", 900000, SourceQualities.Lossless, true)]
    public async Task Download_quality_comes_from_the_returned_media_instead_of_the_requested_level(
        string type, int bitrate, string quality, bool lossless)
    {
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/download/url/v1", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.Equal("exhigh", body.GetProperty("level").GetString());
            Assert.False(body.TryGetProperty("unblock", out _));
            return Json(JsonSerializer.Serialize(new
            {
                code = 200,
                data = new { id = 123, code = 200, url = $"https://media.example/actual.{type}", type, br = bitrate },
            }));
        });

        var info = await Create(factory).ResolveDownloadAsync("123", CancellationToken.None);

        Assert.Equal(type, info.Container);
        Assert.Equal(bitrate / 1000, info.BitrateKbps);
        Assert.Equal(quality, info.Quality);
        Assert.Equal(lossless, info.IsLossless);
        Assert.Single(factory.RequestPaths);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"null\"")]
    public async Task Playback_uses_the_array_endpoint_and_isolates_media_credentials(string freeTrialInfo)
    {
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/url/v1", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.Equal("123", body.GetProperty("id").ToString());
            Assert.Equal("exhigh", body.GetProperty("level").GetString());
            Assert.Equal("false", body.GetProperty("unblock").GetString());
            Assert.Equal(Cookie, body.GetProperty("cookie").GetString());
            Assert.Equal(5, body.EnumerateObject().Count());
            var response = Json(PlaybackMediaJson(freeTrialInfo));
            response.Headers.TryAddWithoutValidation("Set-Cookie", "upstream-secret=must-not-forward");
            return response;
        });
        var source = Assert.IsAssignableFrom<ISourcePlaybackProvider>(Create(factory));

        var info = await source.ResolvePlaybackAsync("123", CancellationToken.None);

        Assert.Equal("https://media.example/song.mp3?sig=media-secret", info.DownloadUrl);
        Assert.Equal(320, info.BitrateKbps);
        Assert.Equal(SourceQualities.High, info.Quality);
        Assert.True(info.UseIsolatedDownloadClient);
        Assert.DoesNotContain(info.RequestHeaders ?? new Dictionary<string, string>(), pair =>
            string.Equals(pair.Key, "Cookie", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pair.Key, "Authorization", StringComparison.OrdinalIgnoreCase));
        var serialized = JsonSerializer.Serialize(info);
        Assert.DoesNotContain("api-only-secret", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("upstream-secret", serialized, StringComparison.Ordinal);
        Assert.Equal("/song/url/v1", Assert.Single(factory.RequestPaths));
    }

    [Fact]
    public async Task Playback_selects_the_requested_id_instead_of_the_first_data_row()
    {
        using var factory = new TestHttpFactory((_, _) => Task.FromResult(Json("""
            {"code":200,"data":[{"id":456,"code":200,"url":"https://media.example/wrong.mp3","br":320000,"type":"mp3"},{"id":123,"code":200,"url":"https://media.example/right.mp3","br":192000,"type":"mp3"}]}
            """)));
        var source = Assert.IsAssignableFrom<ISourcePlaybackProvider>(Create(factory));

        var info = await source.ResolvePlaybackAsync("123", CancellationToken.None);

        Assert.Equal("https://media.example/right.mp3", info.DownloadUrl);
        Assert.Equal(192, info.BitrateKbps);
        Assert.Equal(SourceQualities.Standard, info.Quality);
        Assert.Equal("/song/url/v1", Assert.Single(factory.RequestPaths));
    }

    [Theory]
    [InlineData("exhigh", 1, 320000)]
    [InlineData("higher", 2, 192000)]
    [InlineData("standard", 3, 128000)]
    public async Task Playback_tries_lower_levels_only_until_full_audio_is_available(
        string availableLevel, int requestCount, int bitrate)
    {
        var levels = new List<string>();
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/url/v1", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.Equal("123", body.GetProperty("id").ToString());
            Assert.Equal("false", body.GetProperty("unblock").GetString());
            var level = body.GetProperty("level").GetString()!;
            levels.Add(level);
            return Json(level == availableLevel
                ? JsonSerializer.Serialize(new
                {
                    code = 200,
                    data = new[] { new { id = 123, code = 200, url = $"https://media.example/{level}.mp3", type = "mp3", br = bitrate } },
                })
                : "{\"code\":200,\"data\":[{\"id\":123,\"code\":-101,\"url\":null}]}");
        });
        var source = Assert.IsAssignableFrom<ISourcePlaybackProvider>(Create(factory));

        var info = await source.ResolvePlaybackAsync("123", CancellationToken.None);

        Assert.Equal($"https://media.example/{availableLevel}.mp3", info.DownloadUrl);
        Assert.Equal(bitrate / 1000, info.BitrateKbps);
        Assert.Equal(new[] { "exhigh", "higher", "standard" }.Take(requestCount), levels);
        Assert.Equal(requestCount, factory.RequestPaths.Count);
    }

    [Theory]
    [InlineData("{\"start\":0,\"end\":30000}")]
    [InlineData("{}")]
    [InlineData("\"preview\"")]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("[]")]
    public async Task Playback_rejects_trial_audio_at_every_level(string freeTrialInfo)
    {
        var levels = new List<string>();
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            var body = await ReadBodyAsync(request, token);
            levels.Add(body.GetProperty("level").GetString()!);
            return Json(PlaybackMediaJson(freeTrialInfo));
        });
        var source = Assert.IsAssignableFrom<ISourcePlaybackProvider>(Create(factory));

        await Assert.ThrowsAsync<SourceUnavailableException>(() => source.ResolvePlaybackAsync("123", CancellationToken.None));

        Assert.Equal(new[] { "exhigh", "higher", "standard" }, levels);
        Assert.All(factory.RequestPaths, path => Assert.Equal("/song/url/v1", path));
    }

    [Theory]
    [InlineData("{\"code\":200,\"data\":[{\"id\":456,\"code\":200,\"url\":\"https://media.example/wrong.mp3\"}]}")]
    [InlineData("{\"code\":200,\"data\":[{\"id\":123,\"code\":-101,\"url\":null}]}")]
    [InlineData("{\"code\":200,\"data\":[{\"id\":123,\"code\":-200}]}")]
    [InlineData("{\"code\":200,\"data\":[{\"id\":123,\"code\":404,\"url\":\"https://media.example/song.mp3\"}]}")]
    [InlineData("{\"code\":200,\"data\":[{\"id\":123,\"url\":\"https://media.example/song.mp3\"}]}")]
    [InlineData("{\"code\":200,\"data\":[{\"id\":123,\"code\":null,\"url\":\"https://media.example/song.mp3\"}]}")]
    [InlineData("{\"code\":200,\"data\":[{\"id\":123,\"code\":200,\"url\":\"\"}]}")]
    [InlineData("{\"code\":200,\"data\":[{\"id\":123,\"code\":200,\"url\":null}]}")]
    [InlineData("{\"code\":200,\"data\":[]}")]
    public async Task Playback_requires_success_codes_requested_id_and_nonempty_url(string response)
    {
        using var factory = new TestHttpFactory((_, _) => Task.FromResult(Json(response)));
        var source = Assert.IsAssignableFrom<ISourcePlaybackProvider>(Create(factory));

        await Assert.ThrowsAsync<SourceUnavailableException>(() => source.ResolvePlaybackAsync("123", CancellationToken.None));

        Assert.Equal(3, factory.RequestPaths.Count);
        Assert.All(factory.RequestPaths, path => Assert.Equal("/song/url/v1", path));
    }

    [Theory]
    [InlineData("search", 503)]
    [InlineData("detail", 503)]
    [InlineData("resolve", 503)]
    [InlineData("lazy", 503)]
    [InlineData("refresh", 503)]
    [InlineData("playback", 503)]
    [InlineData("search", 429)]
    [InlineData("detail", 429)]
    [InlineData("resolve", 429)]
    [InlineData("lazy", 429)]
    [InlineData("refresh", 429)]
    [InlineData("playback", 429)]
    public async Task Service_failures_remain_transient_resolver_errors(string operation, int status)
    {
        using var factory = new TestHttpFactory((_, _) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent("response-body-secret")
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(response);
        });
        IMusicSourceProvider source = Create(factory);

        var error = await Assert.ThrowsAsync<AudioUrlResolutionException>(() => InvokeAsync(source, operation, CancellationToken.None));

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.True(error.IsTransient);
        Assert.Equal(status == 429 ? "resolver_rate_limited" : "resolver_service_unavailable", error.ReasonCode);
        Assert.DoesNotContain("response-body-secret", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("api-only-secret", error.ToString(), StringComparison.Ordinal);
        Assert.Single(factory.RequestPaths);
    }

    [Theory]
    [InlineData("resolve", 403)]
    [InlineData("resolve", 429)]
    [InlineData("resolve", 503)]
    [InlineData("playback", 403)]
    [InlineData("playback", 429)]
    [InlineData("playback", 503)]
    public async Task Api_error_codes_in_successful_http_responses_remain_resolver_errors(string operation, int code)
    {
        using var factory = new TestHttpFactory((_, _) =>
        {
            var media = new { id = 123, code = 200, url = "https://media.example/song.mp3" };
            return Task.FromResult(Json(operation == "playback"
                ? JsonSerializer.Serialize(new { code, data = new[] { media } })
                : JsonSerializer.Serialize(new { code, data = media })));
        });
        IMusicSourceProvider source = Create(factory);

        var error = await Assert.ThrowsAsync<AudioUrlResolutionException>(() => InvokeAsync(source, operation, CancellationToken.None));

        Assert.Equal((HttpStatusCode)code, error.StatusCode);
        Assert.Equal(code is 429 or 503, error.IsTransient);
        Assert.Single(factory.RequestPaths);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("detail")]
    [InlineData("resolve")]
    [InlineData("lazy")]
    [InlineData("refresh")]
    [InlineData("playback")]
    public async Task Transport_failures_are_not_converted_to_missing_resources(string operation)
    {
        using var factory = new TestHttpFactory((_, _) => throw new HttpRequestException("transport-secret api-only-secret"));
        IMusicSourceProvider source = Create(factory);

        var error = await Assert.ThrowsAsync<AudioUrlResolutionException>(() => InvokeAsync(source, operation, CancellationToken.None));

        Assert.True(error.IsTransient);
        Assert.Equal("resolver_transport_failed", error.ReasonCode);
        Assert.DoesNotContain("transport-secret", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("api-only-secret", error.ToString(), StringComparison.Ordinal);
        Assert.Single(factory.RequestPaths);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("detail")]
    [InlineData("resolve")]
    [InlineData("lazy")]
    [InlineData("refresh")]
    [InlineData("playback")]
    public async Task Caller_cancellation_propagates_from_the_http_request(string operation)
    {
        using var cancellation = new CancellationTokenSource();
        using var factory = new TestHttpFactory((_, token) =>
        {
            Assert.True(token.CanBeCanceled);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The caller token did not reach the HTTP request.");
        });
        IMusicSourceProvider source = Create(factory);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeAsync(source, operation, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Single(factory.RequestPaths);
    }

    [Fact]
    public async Task Lazy_resolution_stops_before_requesting_the_next_quality()
    {
        var requestedLevels = new List<string>();
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/download/url/v1", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.False(body.TryGetProperty("unblock", out _));
            requestedLevels.Add(body.GetProperty("level").GetString()!);
            return Json(DownloadMediaJson());
        });
        IMusicSourceProvider source = Create(factory);
        var lazy = Assert.IsAssignableFrom<ILazySourceDownloadProvider>(source);
        var candidates = lazy.ResolveDownloadCandidatesLazilyAsync("123",
            [AudioQualityLevel.High320K, AudioQualityLevel.Below320K], CancellationToken.None);
        Assert.Empty(factory.RequestPaths);
        var seen = 0;

        await foreach (var candidate in candidates)
        {
            Assert.Equal(320, candidate.BitrateKbps);
            seen++;
            break;
        }

        Assert.Equal(1, seen);
        Assert.Equal(new[] { "exhigh" }, requestedLevels);
        Assert.Equal("/song/download/url/v1", Assert.Single(factory.RequestPaths));
    }

    [Fact]
    public async Task Lazy_quality_chain_maps_lossless_320_and_192_in_order()
    {
        var requestedLevels = new List<string>();
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/download/url/v1", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.Equal("123", body.GetProperty("id").ToString());
            Assert.False(body.TryGetProperty("unblock", out _));
            Assert.Equal(Cookie, body.GetProperty("cookie").GetString());
            var level = body.GetProperty("level").GetString()!;
            requestedLevels.Add(level);
            var type = level == "lossless" ? "flac" : "mp3";
            var bitrate = level switch { "lossless" => 900000, "exhigh" => 320000, "higher" => 192000, _ => 0 };
            return Json(JsonSerializer.Serialize(new
            {
                code = 200,
                data = new { id = 123, code = 200, url = $"https://media.example/{level}.{type}", type, br = bitrate, time = 269000, expi = 120 },
            }));
        });
        IMusicSourceProvider source = Create(factory);
        var lazy = Assert.IsAssignableFrom<ILazySourceDownloadProvider>(source);
        var candidates = new List<SourceDownloadInfo>();

        await foreach (var candidate in lazy.ResolveDownloadCandidatesLazilyAsync("123",
            [AudioQualityLevel.Lossless, AudioQualityLevel.High320K, AudioQualityLevel.Below320K], CancellationToken.None))
            candidates.Add(candidate);

        Assert.Equal(new[] { "lossless", "exhigh", "higher" }, requestedLevels);
        Assert.Equal(new int?[] { 900, 320, 192 }, candidates.Select(candidate => candidate.BitrateKbps));
        Assert.Equal(new[] { SourceQualities.Lossless, SourceQualities.High, SourceQualities.Standard }, candidates.Select(candidate => candidate.Quality));
        Assert.Equal(new[] { true, false, false }, candidates.Select(candidate => candidate.IsLossless));
        Assert.All(candidates, candidate => Assert.True(candidate.UseIsolatedDownloadClient));
        Assert.Equal(3, factory.RequestPaths.Count);
    }

    [Fact]
    public async Task Lazy_download_skips_an_unavailable_object_before_resolving_the_next_requested_quality()
    {
        var levels = new List<string>();
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/download/url/v1", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.False(body.TryGetProperty("unblock", out _));
            var level = body.GetProperty("level").GetString()!;
            levels.Add(level);
            return Json(level == "lossless"
                ? "{\"code\":200,\"data\":{\"id\":123,\"code\":-101,\"url\":null}}"
                : DownloadMediaJson());
        });
        var lazy = Assert.IsAssignableFrom<ILazySourceDownloadProvider>(Create(factory));
        SourceDownloadInfo? audio = null;

        await foreach (var candidate in lazy.ResolveDownloadCandidatesLazilyAsync("123",
            [AudioQualityLevel.Lossless, AudioQualityLevel.High320K, AudioQualityLevel.Below320K], CancellationToken.None))
        {
            audio = candidate;
            break;
        }

        Assert.NotNull(audio);
        Assert.Equal(320, audio.BitrateKbps);
        Assert.Equal(new[] { "lossless", "exhigh" }, levels);
        Assert.Equal(2, factory.RequestPaths.Count);
    }

    [Fact]
    public async Task Refresh_uses_the_download_endpoint_and_preserves_the_original_requested_level()
    {
        var requestedLevels = new List<string>();
        using var factory = new TestHttpFactory(async (request, token) =>
        {
            Assert.Equal("/song/download/url/v1", request.RequestUri!.AbsolutePath);
            var body = await ReadBodyAsync(request, token);
            Assert.Equal("123", body.GetProperty("id").ToString());
            Assert.False(body.TryGetProperty("unblock", out _));
            requestedLevels.Add(body.GetProperty("level").GetString()!);
            return Json(JsonSerializer.Serialize(new
            {
                code = 200,
                data = new { id = 123, code = 200, url = $"https://media.example/refresh-{requestedLevels.Count}.mp3", type = "mp3", br = 128000 },
            }));
        });
        var source = Create(factory);
        var lazy = Assert.IsAssignableFrom<ILazySourceDownloadProvider>(source);
        SourceDownloadInfo? original = null;
        await foreach (var candidate in lazy.ResolveDownloadCandidatesLazilyAsync("123",
            [AudioQualityLevel.Below320K], CancellationToken.None))
        {
            original = candidate;
            break;
        }
        Assert.NotNull(original);
        Assert.Equal(128, original.BitrateKbps);
        Assert.Equal(SourceQualities.Standard, original.Quality);

        var refreshed = await lazy.RefreshDownloadAsync("123", original, CancellationToken.None);

        Assert.NotNull(refreshed);
        Assert.Equal("https://media.example/refresh-2.mp3", refreshed.DownloadUrl);
        Assert.Equal(original.ResourceId, refreshed.ResourceId);
        Assert.Equal(original.ResolverId, refreshed.ResolverId);
        Assert.Equal(128, refreshed.BitrateKbps);
        Assert.Equal(new[] { "higher", "higher" }, requestedLevels);
        Assert.Equal(2, factory.RequestPaths.Count);
    }

    [Fact]
    public async Task Download_refresh_rejects_a_playback_resource_without_making_a_download_request()
    {
        using var factory = new TestHttpFactory((_, _) => Task.FromResult(Json(PlaybackMediaJson())));
        var source = Create(factory);
        var audio = await Assert.IsAssignableFrom<ISourcePlaybackProvider>(source)
            .ResolvePlaybackAsync("123", CancellationToken.None);

        var refreshed = await Assert.IsAssignableFrom<ILazySourceDownloadProvider>(source)
            .RefreshDownloadAsync("123", audio, CancellationToken.None);

        Assert.Null(refreshed);
        Assert.Equal("/song/url/v1", Assert.Single(factory.RequestPaths));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("123,456")]
    [InlineData("../123")]
    [InlineData("123?cookie=injected")]
    [InlineData("123\"},\"cookie\":\"injected")]
    public async Task Invalid_track_ids_fail_before_any_http_request(string trackId)
    {
        using var factory = new TestHttpFactory((_, _) => throw new InvalidOperationException("Invalid IDs must not reach HTTP."));
        IMusicSourceProvider source = Create(factory);

        foreach (var operation in new[] { "detail", "resolve", "lazy", "refresh", "playback" })
        {
            var error = await Record.ExceptionAsync(() => InvokeAsync(source, operation, CancellationToken.None, trackId));
            Assert.NotNull(error);
            Assert.Empty(factory.RequestPaths);
        }
    }

    [Fact]
    public async Task Adapter_reports_a_resolved_url_without_claiming_a_downloaded_file()
    {
        using var factory = new TestHttpFactory((_, _) => Task.FromResult(Json(DownloadMediaJson())));
        var options = EnabledOptions();
        var source = new NeteaseEnhancedSourceProvider(factory, Options.Create(options));
        var adapter = new NeteaseEnhancedProviderAdapter(source, Options.Create(options));

        var result = await adapter.DownloadAsync(new DownloadRequest("123", AudioQualityLevel.High320K,
            "unused-output-directory", "track"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(DownloadStage.Resolved, result.Stage);
        Assert.Equal("netease", result.ProviderName);
        Assert.Equal("123", result.ProviderTrackId);
        Assert.Equal("https://media.example/song.mp3?sig=media-secret", result.DownloadUrl);
        Assert.Equal(AudioFormat.Mp3, result.Format);
        Assert.Equal(AudioQualityLevel.High320K, result.Quality);
        Assert.Null(result.FilePath);
        Assert.False(result.HasAudioFile);
        Assert.Null(result.Probed);
        Assert.Equal(0, result.FileSize);
        Assert.Equal("/song/download/url/v1", Assert.Single(factory.RequestPaths));
    }

    private static void AssertSong(SourceSearchResult track)
    {
        Assert.Equal("netease", track.Provider);
        Assert.Equal("123", track.ProviderTrackId);
        Assert.Equal("晴天", track.Title);
        Assert.Equal(new[] { "周杰伦", "合唱艺人" }, track.Artists);
        Assert.Equal("叶惠美", track.AlbumTitle);
        Assert.Equal(269000L, track.DurationMs);
        Assert.Equal("https://images.example/cover.jpg", track.CoverUrl);
        Assert.Equal(2003, track.ReleaseYear);
        Assert.True(track.IsLosslessAvailable);
        Assert.Equal(SourceQualities.Lossless, track.Quality);
    }

    private static SourceDownloadOptions EnabledOptions(string cookie = Cookie)
    {
        var options = new SourceDownloadOptions();
        options.NeteaseEnhanced.Enabled = true;
        options.NeteaseEnhanced.BaseUrl = "http://127.0.0.1:3001";
        options.NeteaseEnhanced.Cookie = cookie;
        return options;
    }

    private static IMusicSourceProvider Create(TestHttpFactory factory, string cookie = Cookie) =>
        new NeteaseEnhancedSourceProvider(factory, Options.Create(EnabledOptions(cookie)));

    private static async Task InvokeAsync(IMusicSourceProvider source, string operation, CancellationToken token, string trackId = "123")
    {
        switch (operation)
        {
            case "search":
                await source.SearchAsync("晴天", 7, token);
                break;
            case "detail":
                await source.GetTrackAsync(trackId, token);
                break;
            case "resolve":
                await source.ResolveDownloadAsync(trackId, token);
                break;
            case "playback":
                await Assert.IsAssignableFrom<ISourcePlaybackProvider>(source).ResolvePlaybackAsync(trackId, token);
                break;
            case "refresh":
                await Assert.IsAssignableFrom<ILazySourceDownloadProvider>(source)
                    .RefreshDownloadAsync(trackId, PreviousDownloadInfo(trackId), token);
                break;
            case "lazy":
                var lazy = Assert.IsAssignableFrom<ILazySourceDownloadProvider>(source);
                await using (var candidates = lazy.ResolveDownloadCandidatesLazilyAsync(trackId,
                    [AudioQualityLevel.High320K], token).GetAsyncEnumerator())
                    await candidates.MoveNextAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static SourceDownloadInfo PreviousDownloadInfo(string trackId) =>
        FrameworkFixtures.Info("https://media.example/expired.mp3", false, 320, "mp3") with
        {
            ResolverId = "netease-enhanced",
            ResourceId = $"netease:{trackId}:exhigh",
        };

    private static string DownloadMediaJson(string freeTrialInfo = "null") => $$"""
        {"code":200,"data":{"id":123,"code":200,"url":"https://media.example/song.mp3?sig=media-secret","type":"mp3","br":320000,"time":269000,"expi":120,"freeTrialInfo":{{freeTrialInfo}} } }
        """;

    private static string PlaybackMediaJson(string freeTrialInfo = "null") => $$"""
        {"code":200,"data":[{"id":123,"code":200,"url":"https://media.example/song.mp3?sig=media-secret","type":"mp3","br":320000,"time":269000,"expi":120,"freeTrialInfo":{{freeTrialInfo}}}]}
        """;

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> CacheByMethodAndUri(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        // 模拟上游成功响应缓存：忽略 POST body（包含关键词、曲目 ID 和账号 Cookie）。
        var cache = new Dictionary<(HttpMethod Method, string Uri), string>();
        return async (request, token) =>
        {
            var key = (request.Method, request.RequestUri!.AbsoluteUri);
            if (cache.TryGetValue(key, out var cached))
                return Json(cached);
            var response = await respond(request, token);
            if (response.StatusCode == HttpStatusCode.OK)
                cache[key] = await response.Content.ReadAsStringAsync(token);
            return response;
        };
    }

    private static async Task<JsonElement> ReadBodyAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        return document.RootElement.Clone();
    }

    private sealed class TestHttpFactory : IHttpClientFactory, IDisposable
    {
        private readonly TestHandler handler;
        private readonly List<HttpClient> clients = [];
        public List<string> RequestPaths { get; } = [];

        public TestHttpFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            handler = new TestHandler((request, token) =>
            {
                RequestPaths.Add(request.RequestUri!.AbsolutePath);
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("http://127.0.0.1:3001", request.RequestUri.GetLeftPart(UriPartial.Authority));
                Assert.Matches(@"^\?_requestNonce=[0-9a-f]{32}$", request.RequestUri.Query);
                Assert.Equal(string.Empty, request.RequestUri.Fragment);
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.Null(request.Headers.Authorization);
                Assert.NotNull(request.Content);
                Assert.Equal("application/json", request.Content.Headers.ContentType?.MediaType);
                return respond(request, token);
            });
        }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("netease-enhanced-api", name);
            var client = new HttpClient(handler, disposeHandler: false);
            clients.Add(client);
            return client;
        }

        public void Dispose()
        {
            foreach (var client in clients)
                client.Dispose();
            handler.Dispose();
        }
    }

    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
