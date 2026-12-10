using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ShineMusic.Tools.ApiProbe;

public sealed record ProbeOptions(string? Username = null, string? Password = null, string? TestAudio = null,
    TimeSpan? PollTimeout = null, TimeSpan? PollInterval = null);

/// <summary>HTTP checks against a running API. The caller owns the injected client and writer.</summary>
public sealed class ProbeRunner
{
    private readonly HttpClient client;
    private readonly TextWriter output;
    private readonly ProbeOptions options;
    private readonly List<Step> steps = [];

    public ProbeRunner(HttpClient client, TextWriter output, ProbeOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        this.client = client;
        this.output = output;
        this.options = options;
    }

    private bool HaveCredentials => !string.IsNullOrEmpty(options.Username) && !string.IsNullOrEmpty(options.Password);

    public async Task<int> RunSmokeAsync(CancellationToken cancellationToken = default)
    {
        steps.Clear();
        var response = await SendAsync(HttpMethod.Get, "/health", cancellationToken: cancellationToken).ConfigureAwait(false);
        Record("健康检查", "GET", "/health", "200 + status=ok", response, [200],
            Text(response.Body, "status") == "ok", "响应体缺少 status=ok");
        response = await SendAsync(HttpMethod.Get, "/api/v1/admin/library/import-items?page=1&pageSize=1", cancellationToken: cancellationToken).ConfigureAwait(false);
        Record("匿名访问管理端点被拒", "GET", "/api/v1/admin/library/import-items", "401/403", response, [401, 403]);

        if (HaveCredentials)
        {
            var token = await LoginAsync(cancellationToken).ConfigureAwait(false);
            // A failed login is not permission to proceed with anonymous writes.
            if (token is null) { PrintResults(); return 1; }
            response = await SendAsync(HttpMethod.Post, "/api/v1/auth/login",
                new { username = options.Username, password = "definitely-wrong-xxxxxxxx" }, cancellationToken: cancellationToken).ConfigureAwait(false);
            Record("错误密码被拒（反例）", "POST", "/api/v1/auth/login", "401", response, [401]);
            (string Name, string Path)[] reads = [
                ("导入条目列表", "/api/v1/admin/library/import-items?page=1&pageSize=5"),
                ("导入批次列表", "/api/v1/admin/library/imports?page=1&pageSize=5"),
                ("音源任务列表", "/api/v1/admin/source-downloads/tasks?page=1&pageSize=5"),
                ("未匹配清单", "/api/v1/admin/source-downloads/unmatched?page=1&pageSize=5"),
                ("消息队列监控", "/api/v1/admin/mq/queues")];
            foreach (var (name, path) in reads)
            {
                response = await SendAsync(HttpMethod.Get, path, token: token, cancellationToken: cancellationToken).ConfigureAwait(false);
                Record(name, "GET", path, name == "消息队列监控" ? "200 或非 5xx" : "200", response,
                    name == "消息队列监控" ? [200, 400, 401, 403, 404, 409, 429] : [200]);
            }
            await CheckPlaylistAsync(token, cancellationToken).ConfigureAwait(false);
            response = await SendAsync(HttpMethod.Post, "/api/v1/me/uploads/precheck", new { files = Array.Empty<object>() }, token, cancellationToken: cancellationToken).ConfigureAwait(false);
            Record("上传预检", "POST", "/api/v1/me/uploads/precheck", "200/400", response, [200, 400]);
            const string search = "/api/v1/admin/source-downloads/search?query=%E6%99%B4%E5%A4%A9&limit=3";
            response = await SendAsync(HttpMethod.Get, search, token: token, timeout: TimeSpan.FromSeconds(35), cancellationToken: cancellationToken).ConfigureAwait(false);
            Record("管理端聚合搜索", "GET", search, "200 或非 5xx", response, [200, 400, 401, 403, 404, 429]);
        }
        response = await SendAsync(HttpMethod.Get, "/api/v1/tracks?page=1&pageSize=5", cancellationToken: cancellationToken).ConfigureAwait(false);
        Record("曲库分页查询", "GET", "/api/v1/tracks", "200 + total", response, [200],
            response.Body is JsonObject body && body.ContainsKey("total"), "缺少分页 total 字段");
        PrintResults();
        if (!HaveCredentials)
        {
            output.WriteLine("未设置 SMOKE_ADMIN_USERNAME / SMOKE_ADMIN_PASSWORD，已跳过鉴权步骤。");
            return 2;
        }
        return steps.All(step => step.Ok) ? 0 : 1;
    }

    private async Task<string?> LoginAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/auth/login",
            new { username = options.Username, password = options.Password }, cancellationToken: cancellationToken).ConfigureAwait(false);
        var token = Text(response.Body, "accessToken");
        Record("管理员登录", "POST", "/api/v1/auth/login", "200 + accessToken", response, [200],
            !string.IsNullOrEmpty(token), "未取得 accessToken");
        return response.Status == 200 && !string.IsNullOrEmpty(token) ? token : null;
    }

    private async Task CheckPlaylistAsync(string token, CancellationToken cancellationToken)
    {
        var name = "E2E-Smoke-Playlist-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var response = await SendAsync(HttpMethod.Post, "/api/v1/me/playlists", new { name, description = "smoke test" }, token, cancellationToken: cancellationToken).ConfigureAwait(false);
        var id = FindId(response.Body);
        Record("创建歌单", "POST", "/api/v1/me/playlists", "200/201 + id", response, [200, 201], !string.IsNullOrEmpty(id), "响应中找不到歌单 Id");
        if (string.IsNullOrEmpty(id)) return;
        try
        {
            response = await SendAsync(HttpMethod.Get, "/api/v1/me/playlists?page=1&pageSize=20", token: token, cancellationToken: cancellationToken).ConfigureAwait(false);
            Record("歌单列表可读回新建项", "GET", "/api/v1/me/playlists", "200 且包含新建歌单", response, [200],
                response.Body?.ToJsonString().Contains(name, StringComparison.Ordinal) == true, "新建歌单未出现在列表");
        }
        finally
        {
            // Cleanup still runs if the main probe is cancelled.
            response = await SendAsync(HttpMethod.Delete, "/api/v1/me/playlists/" + Uri.EscapeDataString(id), token: token, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            Record("清理测试歌单", "DELETE", "/api/v1/me/playlists/" + id, "200/204", response, [200, 204]);
        }
    }

    public async Task<int> RunUploadToStreamAsync(CancellationToken cancellationToken = default)
    {
        steps.Clear();
        var response = await SendAsync(HttpMethod.Get, "/health", cancellationToken: cancellationToken).ConfigureAwait(false);
        Record("健康检查", "GET", "/health", "200", response, [200]);
        if (!HaveCredentials)
        {
            output.WriteLine("缺少凭据，设置 SMOKE_ADMIN_USERNAME / SMOKE_ADMIN_PASSWORD 后重试。");
            PrintResults();
            return 2;
        }
        var token = await LoginAsync(cancellationToken).ConfigureAwait(false);
        if (token is null) { PrintResults(); return 1; }
        if (string.IsNullOrEmpty(options.TestAudio) || !File.Exists(options.TestAudio))
        {
            Record("上传测试音频", "POST", "/api/v1/me/uploads", "202", new Reply(0, null), [], false, "测试音频不存在；请设置 SMOKE_TEST_AUDIO");
            PrintResults();
            return 1;
        }
        using (var multipart = new MultipartFormDataContent())
        {
            var file = new StreamContent(File.OpenRead(options.TestAudio));
            file.Headers.ContentType = new MediaTypeHeaderValue(ContentType(options.TestAudio));
            multipart.Add(file, "files", Path.GetFileName(options.TestAudio));
            response = await SendAsync(HttpMethod.Post, "/api/v1/me/uploads", token: token, content: multipart,
                timeout: TimeSpan.FromSeconds(60), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        var queued = (response.Body as JsonObject)?["queued"] as JsonArray;
        var batchId = Text(response.Body, "batchId") ?? Text(response.Body, "batch_id");
        var itemId = queued is { Count: > 0 } ? Text(queued[0], "itemId") ?? Text(queued[0], "item_id") : null;
        var reused = (response.Body as JsonObject)?["referenced"] is JsonArray { Count: > 0 };
        var uploadNote = reused && queued is not { Count: > 0 }
            ? "音频已被本人私人原件复用，未执行新文件处理；请使用新的测试音频验证完整链路"
            : "响应中无 batchId 或 queued.itemId";
        Record("上传测试音频", "POST", "/api/v1/me/uploads", "202 + queued.itemId", response, [202],
            !string.IsNullOrEmpty(itemId) && !string.IsNullOrEmpty(batchId), uploadNote);
        if (string.IsNullOrEmpty(itemId) || string.IsNullOrEmpty(batchId) || response.Status != 202) { PrintResults(); return 1; }

        // User uploads enter the private library; administrator import endpoints exclude these items.
        var itemPath = "/api/v1/me/uploads/" + Uri.EscapeDataString(batchId);
        var timer = Stopwatch.StartNew();
        var budget = options.PollTimeout ?? TimeSpan.FromSeconds(120);
        JsonNode? item = null;
        string? finalStatus = null;
        while (timer.Elapsed < budget)
        {
            response = await SendAsync(HttpMethod.Get, itemPath, token: token, timeout: budget - timer.Elapsed, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (response.Status == 200)
            {
                item = ((response.Body as JsonObject)?["items"] as JsonArray)?.FirstOrDefault(candidate =>
                    Text(candidate, "itemId") == itemId || Text(candidate, "item_id") == itemId);
                finalStatus = Text(item, "status");
                if (finalStatus is "published" or "processing_failed" or "validation_failed" or "rejected" or "identity_rejected") break;
            }
            else if (response.Status >= 400)
            {
                Record("转码轮询接口", "GET", itemPath, "200", response, [200]);
                break;
            }
            var remaining = budget - timer.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            var interval = options.PollInterval ?? TimeSpan.FromSeconds(3);
            await Task.Delay(interval < remaining ? interval : remaining, cancellationToken).ConfigureAwait(false);
        }
        var trackId = Text(item, "trackId") ?? Text(item, "track_id");
        Record("私有入库完成轮询", "POLL", itemPath, "published + trackId", new Reply(finalStatus is null ? 0 : 200, item), [200],
            finalStatus == "published" && !string.IsNullOrEmpty(trackId), "私有入库未完成、需人工确认或缺少 trackId");
        if (finalStatus != "published" || string.IsNullOrEmpty(trackId)) { PrintResults(); return 1; }

        response = await SendAsync(HttpMethod.Get, "/api/v1/me/library?page=1&pageSize=200", token: token, cancellationToken: cancellationToken).ConfigureAwait(false);
        var libraryItems = (response.Body as JsonObject)?["items"] as JsonArray;
        Record("本人曲库查询", "GET", "/api/v1/me/library", "200 + 包含入库 trackId", response, [200],
            libraryItems?.Any(candidate => Text(candidate, "trackId") == trackId || Text(candidate, "track_id") == trackId) == true,
            "本人曲库中未找到刚入库的曲目");
        if (!string.IsNullOrEmpty(trackId))
        {
            var streamPath = "/api/v1/tracks/" + Uri.EscapeDataString(trackId) + "/stream";
            await CheckStreamAsync(streamPath, token, false, cancellationToken).ConfigureAwait(false);
            await CheckStreamAsync(streamPath, token, true, cancellationToken).ConfigureAwait(false);
        }
        PrintResults();
        return steps.All(step => step.Ok) ? 0 : 1;
    }

    private async Task CheckStreamAsync(string path, string token, bool range, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, path, token);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("audio/*"));
        if (range) request.Headers.Range = new RangeHeaderValue(0, 15);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var status = 0;
        var valid = false;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            status = (int)response.StatusCode;
            var isAudio = response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[81920];
            long bytes = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                bytes += read;
                if (range && bytes > 16) break;
            }
            var contentRange = response.Content.Headers.ContentRange;
            valid = isAudio && bytes > 0 && (!range || (status == 206 && bytes == 16
                && contentRange is { Unit: "bytes", From: 0, To: 15 }));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        Record(range ? "音频流(Range 0-15)" : "音频流(无Range)", "GET", path,
            range ? "206 + 16 audio bytes" : "200/206 + audio bytes", new Reply(status, null), range ? [206] : [200, 206],
            valid, "音频状态、类型、内容或 Range 响应不符合预期");
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, string? token)
    {
        var request = new HttpRequestMessage(method, path.TrimStart('/'));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private async Task<Reply> SendAsync(HttpMethod method, string path, object? body = null, string? token = null,
        HttpContent? content = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(method, path, token);
        request.Content = content ?? (body is null ? null : JsonContent.Create(body));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var duration = timeout ?? TimeSpan.FromSeconds(20);
        if (duration <= TimeSpan.Zero) return new Reply(0, null);
        cancellation.CancelAfter(duration);
        try
        {
            using var response = await client.SendAsync(request, cancellation.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellation.Token).ConfigureAwait(false);
            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(text); }
            catch (JsonException) { /* Non-JSON responses fail the relevant body assertions. */ }
            var status = (int)response.StatusCode;
            if (status is 204 or 304) return new Reply(status, null);
            var valid = parsed is JsonObject envelope && envelope.ContainsKey("data") && envelope.ContainsKey("error")
                && (response.IsSuccessStatusCode
                    ? envelope["error"] is null
                    : envelope["data"] is null && envelope["error"] is JsonObject error
                        && !string.IsNullOrWhiteSpace(Text(error, "code"))
                        && !string.IsNullOrWhiteSpace(Text(error, "message"))
                        && !string.IsNullOrWhiteSpace(Text(error, "traceId")));
            return new Reply(status, response.IsSuccessStatusCode && valid ? parsed!["data"] : parsed, valid);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new Reply(0, null);
        }
    }

    private void Record(string name, string method, string path, string expected, Reply reply, int[] acceptable,
        bool condition = true, string note = "")
    {
        var ok = reply.Status < 500 && acceptable.Contains(reply.Status) && condition && reply.EnvelopeValid;
        steps.Add(new Step(name, method, path, expected, reply.Status, ok,
            reply.Status >= 500 ? "服务端 5xx，必须排查" : !reply.EnvelopeValid ? "响应不符合统一 JSON 信封协议" : ok ? "" : note));
    }

    private void PrintResults()
    {
        output.WriteLine("步骤 | 方法 | 期望 | 实际 | 结论 | 路径");
        foreach (var step in steps)
        {
            output.WriteLine(FormattableString.Invariant($"{step.Name} | {step.Method} | {step.Expected} | {step.Status} | {(step.Ok ? "PASS" : "FAIL")} | {step.Path}"));
            if (step.Note.Length > 0) output.WriteLine("  " + step.Note);
        }
        output.WriteLine(FormattableString.Invariant($"合计 {steps.Count} 步：通过 {steps.Count(step => step.Ok)} / 失败 {steps.Count(step => !step.Ok)}；5xx {steps.Count(step => step.Status >= 500)} 处"));
    }

    private static string? Text(JsonNode? node, string key) => node is JsonObject obj && obj[key] is JsonValue value
        && value.TryGetValue<string>(out var text) ? text : null;

    private static string? FindId(JsonNode? node)
    {
        foreach (var key in new[] { "id", "playlistId", "playlist_id" })
            if (Text(node, key) is { Length: > 0 } id) return id;
        if (node is JsonObject obj)
            foreach (var key in new[] { "data", "item", "playlist" })
                if (FindId(obj[key]) is { Length: > 0 } nested) return nested;
        return null;
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".flac" => "audio/flac", ".mp3" => "audio/mpeg", ".wav" => "audio/wav", ".m4a" => "audio/mp4",
        ".ogg" => "audio/ogg", ".aac" => "audio/aac", _ => "application/octet-stream"
    };

    private sealed record Reply(int Status, JsonNode? Body, bool EnvelopeValid = true);
    private sealed record Step(string Name, string Method, string Path, string Expected, int Status, bool Ok, string Note);
}
