using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

/// <summary>账户流程的离线协议、凭据边界及二维码生命周期回归；不访问真实网易服务。</summary>
public sealed class NeteaseEnhancedAccountTests
{
    private const string ExistingCookie = "MUSIC_U=existing-account-secret; __csrf=existing-csrf";
    private const string AuthorizedCookie = "MUSIC_U=new-account-secret; __csrf=new-csrf";
    private const string AuthenticatedStatus = """
        {"data":{"code":200,"account":{"id":42},"profile":{"userId":42,"nickname":"测试账号","avatarUrl":"https://images.example/avatar.png"}},"cookie":"MUSIC_U=response-only-secret"}
        """;
    private const string DisconnectedStatus = """
        {"data":{"code":200,"account":null,"profile":null}}
        """;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public async Task Status_without_a_stored_cookie_is_unconfigured_and_never_calls_upstream(string? cookie)
    {
        using var fixture = new AccountFixture(cookie);

        var status = await fixture.Service.GetStatusAsync(CancellationToken.None);

        Assert.False(status.Configured);
        Assert.False(status.Authenticated);
        Assert.Null(status.UserId);
        Assert.Null(status.Nickname);
        Assert.Null(status.AvatarUrl);
        Assert.Equal(1, fixture.Store.ReadCount);
        Assert.Empty(fixture.Requests);
        Assert.Equal(0, fixture.ClientCount);
        AssertSafeResponse(status);
    }

    [Fact]
    public async Task Status_accepts_data_code_200_without_a_root_code_and_exposes_only_public_account_fields()
    {
        using var fixture = new AccountFixture(ExistingCookie);

        var status = await fixture.Service.GetStatusAsync(CancellationToken.None);

        Assert.True(status.Configured);
        Assert.True(status.Authenticated);
        Assert.Equal("42", status.UserId);
        Assert.Equal("测试账号", status.Nickname);
        Assert.Equal("https://images.example/avatar.png", status.AvatarUrl);
        Assert.Null(status.Message);
        var request = Assert.Single(fixture.Requests);
        Assert.Equal("/login/status", request.Path);
        Assert.Equal(ExistingCookie, request.Body.GetProperty("cookie").GetString());
        Assert.Empty(fixture.Store.SavedCookies);
        AssertSafeResponse(status);
    }

    [Fact]
    public async Task Status_can_identify_the_account_when_profile_is_absent()
    {
        using var fixture = new AccountFixture(ExistingCookie)
        {
            StatusJson = """{"data":{"code":200,"account":{"id":99},"profile":null}}"""
        };

        var status = await fixture.Service.GetStatusAsync(CancellationToken.None);

        Assert.True(status.Authenticated);
        Assert.Equal("99", status.UserId);
        Assert.Null(status.Nickname);
        Assert.Null(status.AvatarUrl);
        AssertSafeResponse(status);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(301)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Status_with_an_expired_account_keeps_configuration_but_does_not_claim_authentication(int code)
    {
        using var fixture = new AccountFixture(ExistingCookie)
        {
            StatusJson = JsonSerializer.Serialize(new { data = new { code, profile = (object?)null, account = (object?)null } })
        };

        var status = await fixture.Service.GetStatusAsync(CancellationToken.None);

        Assert.True(status.Configured);
        Assert.False(status.Authenticated);
        Assert.Null(status.UserId);
        Assert.Null(status.Nickname);
        Assert.Null(status.AvatarUrl);
        Assert.False(string.IsNullOrWhiteSpace(status.Message));
        Assert.Equal(ExistingCookie, fixture.Store.Cookie);
        Assert.Equal(0, fixture.Store.ClearCount);
        Assert.Single(fixture.Requests);
        AssertSafeResponse(status);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Expired_status_codes_do_not_authenticate_stale_identity_fields(int code)
    {
        using var fixture = new AccountFixture(ExistingCookie)
        {
            StatusJson = JsonSerializer.Serialize(new
            {
                data = new { code, account = new { id = 42 }, profile = new { userId = 42, nickname = "stale" } }
            })
        };

        var status = await fixture.Service.GetStatusAsync(CancellationToken.None);

        Assert.True(status.Configured);
        Assert.False(status.Authenticated);
        Assert.Null(status.UserId);
        AssertSafeResponse(status);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Http_authentication_failures_are_reported_as_an_expired_account(HttpStatusCode code)
    {
        using var fixture = new AccountFixture(ExistingCookie)
        {
            OnStatusAsync = _ => Task.FromResult(Json("{}", code))
        };

        var status = await fixture.Service.GetStatusAsync(CancellationToken.None);

        Assert.True(status.Configured);
        Assert.False(status.Authenticated);
        Assert.Null(status.UserId);
        Assert.Empty(fixture.Store.SavedCookies);
        AssertSafeResponse(status);
    }

    [Theory]
    [InlineData(800, "expired")]
    [InlineData(801, "waiting")]
    [InlineData(802, "pending")]
    public async Task Qr_polling_maps_upstream_codes_without_using_or_exposing_the_stored_cookie(int code, string expected)
    {
        using var fixture = new AccountFixture(ExistingCookie)
        {
            CheckJson = JsonSerializer.Serialize(new { code, cookie = AuthorizedCookie })
        };
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);

        var status = await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None);

        Assert.Equal(expected, status.Status);
        Assert.Equal(0, fixture.Store.ReadCount);
        Assert.Empty(fixture.Store.SavedCookies);
        Assert.Equal(new[] { "/login/qr/key", "/login/qr/create", "/login/qr/check" }, fixture.Requests.Select(request => request.Path));
        Assert.All(fixture.Requests, request =>
        {
            Assert.True(request.Body.GetProperty("noCookie").GetBoolean());
            Assert.False(request.Body.TryGetProperty("cookie", out _));
        });
        Assert.Equal(qr.Key, fixture.Requests[^1].Body.GetProperty("key").GetString());
        Assert.StartsWith("data:image/png;base64,", qr.QrImage);
        Assert.Equal($"https://music.163.com/login?codekey={qr.Key}", qr.QrUrl);
        AssertSafeResponse(qr);
        AssertSafeResponse(status);
        if (code == 800)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal("expired", (await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None)).Status);
            Assert.Equal(1, fixture.CheckCount);
        }
    }

    [Fact]
    public async Task Authorized_qr_verifies_the_new_account_before_saving_and_never_returns_its_cookie()
    {
        using var fixture = new AccountFixture(ExistingCookie) { CheckJson = AuthorizedQrJson() };
        var verifying = NewSignal();
        var finishVerification = NewSignal();
        fixture.OnStatusAsync = async token =>
        {
            verifying.TrySetResult(true);
            await finishVerification.Task.WaitAsync(token);
            return Json(AuthenticatedStatus);
        };
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);
        var polling = fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None);
        try
        {
            await verifying.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ExistingCookie, fixture.Store.Cookie);
            Assert.Empty(fixture.Store.SavedCookies);
            var verificationRequest = fixture.Requests[^1];
            Assert.Equal("/login/status", verificationRequest.Path);
            Assert.Equal(AuthorizedCookie, verificationRequest.Body.GetProperty("cookie").GetString());
            Assert.Equal(0, fixture.Store.ReadCount);
        }
        finally { finishVerification.TrySetResult(true); }

        var status = await polling.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("authorized", status.Status);
        Assert.Equal(AuthorizedCookie, Assert.Single(fixture.Store.SavedCookies));
        AssertSafeResponse(status);
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(status, await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None));
        Assert.Equal(1, fixture.CheckCount);
        Assert.Single(fixture.Store.SavedCookies);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("__csrf=not-a-login-cookie")]
    [InlineData("MUSIC_U=")]
    public async Task Authorized_qr_without_a_login_cookie_is_rejected_before_verification_or_storage(string? cookie)
    {
        using var fixture = new AccountFixture(ExistingCookie)
        {
            CheckJson = JsonSerializer.Serialize(new { code = 803, cookie })
        };
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);

        await Assert.ThrowsAsync<AudioUrlResolutionException>(() => fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None));

        Assert.DoesNotContain(fixture.Requests, request => request.Path == "/login/status");
        Assert.Empty(fixture.Store.SavedCookies);
        Assert.Equal(ExistingCookie, fixture.Store.Cookie);
    }

    [Fact]
    public async Task Authorized_qr_with_an_unverified_account_does_not_replace_the_previous_cookie()
    {
        using var fixture = new AccountFixture(ExistingCookie)
        {
            CheckJson = AuthorizedQrJson(),
            StatusJson = DisconnectedStatus
        };
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);

        await Assert.ThrowsAsync<SourceUnavailableException>(() => fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None));

        Assert.Equal("/login/status", fixture.Requests[^1].Path);
        Assert.Equal(ExistingCookie, fixture.Store.Cookie);
        Assert.Empty(fixture.Store.SavedCookies);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Authorized_qr_with_expired_identity_does_not_save_the_new_cookie(int code)
    {
        using var fixture = new AccountFixture(ExistingCookie)
        {
            CheckJson = AuthorizedQrJson(),
            StatusJson = JsonSerializer.Serialize(new
            {
                data = new { code, account = new { id = 42 }, profile = new { userId = 42, nickname = "stale" } }
            })
        };
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);

        await Assert.ThrowsAsync<SourceUnavailableException>(() => fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None));

        Assert.Equal(ExistingCookie, fixture.Store.Cookie);
        Assert.Empty(fixture.Store.SavedCookies);
    }

    [Fact]
    public async Task Unknown_qr_protocol_codes_fail_instead_of_becoming_a_waiting_state()
    {
        using var fixture = new AccountFixture { CheckJson = """{"code":804}""" };
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);

        await Assert.ThrowsAsync<AudioUrlResolutionException>(() => fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None));

        Assert.Empty(fixture.Store.SavedCookies);
        Assert.Equal(1, fixture.CheckCount);
    }

    [Fact]
    public async Task A_different_actor_cannot_poll_or_authorize_another_actors_qr()
    {
        using var fixture = new AccountFixture { CheckJson = AuthorizedQrJson() };
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);
        var requestCount = fixture.Requests.Length;

        var status = await fixture.Service.CheckQrAsync("admin-b", qr.Key, CancellationToken.None);

        Assert.Equal("expired", status.Status);
        Assert.Equal(requestCount, fixture.Requests.Length);
        Assert.Empty(fixture.Store.SavedCookies);
        Assert.Equal("authorized", (await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None)).Status);
        Assert.Single(fixture.Store.SavedCookies);
        AssertSafeResponse(status);
    }

    [Fact]
    public async Task Creating_a_replacement_qr_invalidates_only_the_same_actors_old_session()
    {
        using var fixture = new AccountFixture();
        var old = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);
        var other = await fixture.Service.CreateQrAsync("admin-b", CancellationToken.None);
        var replacement = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);

        Assert.Equal("expired", (await fixture.Service.CheckQrAsync("admin-a", old.Key, CancellationToken.None)).Status);
        Assert.Equal(0, fixture.CheckCount);
        Assert.Equal("waiting", (await fixture.Service.CheckQrAsync("admin-b", other.Key, CancellationToken.None)).Status);
        Assert.Equal("waiting", (await fixture.Service.CheckQrAsync("admin-a", replacement.Key, CancellationToken.None)).Status);
        Assert.Equal(2, fixture.CheckCount);
        Assert.Empty(fixture.Store.SavedCookies);
    }

    [Fact]
    public async Task Polls_inside_the_two_second_cooldown_reuse_the_last_status()
    {
        using var fixture = new AccountFixture();
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);
        var waiting = await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None);
        fixture.CheckJson = """{"code":802}""";
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1999));

        Assert.Equal(waiting, await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None));
        Assert.Equal(1, fixture.CheckCount);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("pending", (await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None)).Status);
        Assert.Equal(2, fixture.CheckCount);
    }

    [Fact]
    public async Task Qr_expires_at_three_minutes_even_when_recently_polled()
    {
        using var fixture = new AccountFixture();
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromMinutes(3) - TimeSpan.FromSeconds(1));
        Assert.Equal("waiting", (await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None)).Status);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));

        var status = await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None);

        Assert.Equal("expired", status.Status);
        Assert.Equal(1, fixture.CheckCount);
        Assert.Empty(fixture.Store.SavedCookies);
        AssertSafeResponse(status);
    }

    [Fact]
    public async Task Disconnect_clears_credentials_and_invalidates_every_actors_old_qr()
    {
        using var fixture = new AccountFixture(ExistingCookie) { CheckJson = AuthorizedQrJson() };
        var first = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);
        var second = await fixture.Service.CreateQrAsync("admin-b", CancellationToken.None);
        var requestCount = fixture.Requests.Length;

        await fixture.Service.DisconnectAsync(CancellationToken.None);

        Assert.Equal(1, fixture.Store.ClearCount);
        Assert.Null(fixture.Store.Cookie);
        Assert.Equal("expired", (await fixture.Service.CheckQrAsync("admin-a", first.Key, CancellationToken.None)).Status);
        Assert.Equal("expired", (await fixture.Service.CheckQrAsync("admin-b", second.Key, CancellationToken.None)).Status);
        Assert.False((await fixture.Service.GetStatusAsync(CancellationToken.None)).Configured);
        Assert.Equal(requestCount, fixture.Requests.Length);
        Assert.Empty(fixture.Store.SavedCookies);
    }

    [Fact]
    public async Task Disconnect_during_account_verification_prevents_an_in_flight_poll_from_restoring_credentials()
    {
        using var fixture = new AccountFixture(ExistingCookie) { CheckJson = AuthorizedQrJson() };
        var verifying = NewSignal();
        var finishVerification = NewSignal();
        fixture.OnStatusAsync = async token =>
        {
            verifying.TrySetResult(true);
            await finishVerification.Task.WaitAsync(token);
            return Json(AuthenticatedStatus);
        };
        var qr = await fixture.Service.CreateQrAsync("admin-a", CancellationToken.None);
        var polling = fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None);
        try
        {
            await verifying.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Service.DisconnectAsync(CancellationToken.None);
        }
        finally { finishVerification.TrySetResult(true); }

        var status = await polling.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("expired", status.Status);
        Assert.Null(fixture.Store.Cookie);
        Assert.Equal(1, fixture.Store.ClearCount);
        Assert.Empty(fixture.Store.SavedCookies);
        Assert.Equal("expired", (await fixture.Service.CheckQrAsync("admin-a", qr.Key, CancellationToken.None)).Status);
        Assert.Equal(1, fixture.CheckCount);
        AssertSafeResponse(status);
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string AuthorizedQrJson() => JsonSerializer.Serialize(new { code = 803, cookie = AuthorizedCookie });

    private static HttpResponseMessage Json(string json, HttpStatusCode statusCode = HttpStatusCode.OK) => new(statusCode)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static void AssertSafeResponse(object response)
    {
        var json = JsonSerializer.Serialize(response);
        Assert.DoesNotContain("cookie", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("existing-account-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("new-account-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("response-only-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("csrf", json, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record RecordedRequest(string Path, JsonElement Body);

    private sealed class AccountFixture : IHttpClientFactory, IDisposable
    {
        private readonly ConcurrentQueue<RecordedRequest> _requests = new();
        private readonly HttpMessageHandler _handler;
        private int _keySequence;
        public int ClientCount { get; private set; }
        public MemoryCredentialStore Store { get; }
        public ManualTimeProvider Clock { get; } = new();
        public NeteaseEnhancedAccountService Service { get; }
        public RecordedRequest[] Requests => _requests.ToArray();
        public int CheckCount => _requests.Count(request => request.Path == "/login/qr/check");
        public string StatusJson { get; set; } = AuthenticatedStatus;
        public string CheckJson { get; set; } = """{"code":801}""";
        public Func<CancellationToken, Task<HttpResponseMessage>>? OnStatusAsync { get; set; }

        public AccountFixture(string? cookie = null)
        {
            Store = new MemoryCredentialStore(cookie);
            _handler = new DelegateHandler(RespondAsync);
            var options = Options.Create(new SourceDownloadOptions
            {
                NeteaseEnhanced = new NeteaseEnhancedOptions
                {
                    Enabled = true,
                    BaseUrl = "https://enhanced.example.test",
                    Cookie = "MUSIC_U=configuration-must-not-override-store",
                    TimeoutSeconds = 20
                }
            });
            Service = new NeteaseEnhancedAccountService(new NeteaseEnhancedApiClient(this, options, Store), Store, Clock);
        }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("netease-enhanced-api", name);
            ClientCount++;
            return new HttpClient(_handler, disposeHandler: false);
        }

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.NotNull(request.RequestUri);
            Assert.Equal("enhanced.example.test", request.RequestUri.Host);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.DoesNotContain("MUSIC_U", request.RequestUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(request.Content);
            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            var recorded = new RecordedRequest(request.RequestUri.AbsolutePath, body.RootElement.Clone());
            _requests.Enqueue(recorded);
            return recorded.Path switch
            {
                "/login/qr/key" => Json(JsonSerializer.Serialize(new { code = 200, data = new { unikey = $"qr-key-{Interlocked.Increment(ref _keySequence)}" } })),
                "/login/qr/create" => Json(JsonSerializer.Serialize(new
                {
                    code = 200,
                    data = new
                    {
                        qrimg = "data:image/png;base64,aW1hZ2U=",
                        qrurl = $"https://music.163.com/login?codekey={recorded.Body.GetProperty("key").GetString()}"
                    }
                })),
                "/login/qr/check" => Json(CheckJson),
                "/login/status" => OnStatusAsync is null ? Json(StatusJson) : await OnStatusAsync(token),
                _ => throw new InvalidOperationException($"Unexpected account API request: {recorded.Path}")
            };
        }

        public void Dispose()
        {
            Service.Dispose();
            _handler.Dispose();
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class MemoryCredentialStore(string? cookie) : INeteaseCredentialStore
    {
        public string? Cookie { get; private set; } = cookie;
        public int ReadCount { get; private set; }
        public int ClearCount { get; private set; }
        public List<string> SavedCookies { get; } = [];

        public Task<string?> GetCookieAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCount++;
            return Task.FromResult(Cookie);
        }

        public Task SaveCookieAsync(string value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SavedCookies.Add(value);
            Cookie = value;
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClearCount++;
            Cookie = null;
            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }
}
