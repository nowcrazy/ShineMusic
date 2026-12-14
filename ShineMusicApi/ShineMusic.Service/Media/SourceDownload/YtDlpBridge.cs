// 职责：独立歌单元数据解析的 yt-dlp 子进程桥接（DI 单例）。
// 管理路径定位、惰性版本自检和 flat-playlist JSON 读取，不获取音频资源。
// 子进程经信号量限流；二进制缺失或解析失败不会恢复已退役的音乐下载来源。

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;

namespace ShineMusic.Service.SourceDownload;

/// <summary>yt-dlp 歌单元数据条目。</summary>
public sealed record YtDlpEntry(
    string Id,
    string? Title,
    string? Uploader,
    long? DurationMs,
    string? WebpageUrl,
    string? ThumbnailUrl,
    string? Artist,
    string? Album,
    int? ReleaseYear = null);

/// <summary>yt-dlp 歌单（播放列表）元数据：标题 + 条目列表（--flat-playlist --dump-single-json 输出）。</summary>
public sealed record YtDlpPlaylist(string Title, IReadOnlyList<YtDlpEntry> Entries);

/// <summary>yt-dlp 子进程桥接服务（单例，进程退出时由 DI 容器释放信号量）。</summary>
public sealed class YtDlpBridge(
    IOptions<SourceDownloadOptions> options,
    IHostEnvironment environment,
    ILogger<YtDlpBridge> logger) : IDisposable
{
    /// <summary>歌单解析子进程并发上限，避免触发平台限流。</summary>
    private readonly SemaphoreSlim _processGate = new(2, 2);

    /// <summary>自检修 Gate：--version 只跑一次，结果缓存。</summary>
    private readonly SemaphoreSlim _selfCheckGate = new(1, 1);

    private bool? _selfCheckPassed;
    private string? _selfCheckFailure;

    /// <summary>解析后的 yt-dlp 可执行文件绝对路径（相对路径按内容根目录展开）。</summary>
    public string ResolvedExecutablePath
    {
        get
        {
            var configured = options.Value.YtDlp.ExecutablePath;
            return Path.IsPathRooted(configured)
                ? configured
                : Path.GetFullPath(configured, environment.ContentRootPath);
        }
    }

    /// <summary>二进制文件是否存在（同步检查，供 provider 的 IsEnabled 属性使用；不代表自检已通过）。</summary>
    public bool BinaryPresent => File.Exists(ResolvedExecutablePath);

    /// <summary>自检失败的原因说明（供 provider 的 DisabledReason 使用）；未自检或自检通过时为 null。</summary>
    public string? UnavailableReason =>
        !BinaryPresent ? $"yt-dlp executable was not found at {ResolvedExecutablePath}." : _selfCheckFailure;

    /// <summary>确保桥接可用：二进制缺失或 --version 自检失败时抛出 <see cref="SourceUnavailableException"/>。</summary>
    public async Task EnsureAvailableAsync(CancellationToken cancellationToken)
    {
        if (!BinaryPresent)
            throw new SourceUnavailableException($"yt-dlp executable was not found at {ResolvedExecutablePath}.");
        if (_selfCheckPassed == true)
            return;
        await _selfCheckGate.WaitAsync(cancellationToken);
        try
        {
            if (_selfCheckPassed is not null)
            {
                if (_selfCheckPassed.Value) return;
                throw new SourceUnavailableException(_selfCheckFailure ?? "yt-dlp self-check failed.");
            }
            try
            {
                var result = await RunProcessAsync(["--version"], TimeSpan.FromSeconds(15), cancellationToken, acquireGate: false);
                if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StdOut))
                {
                    _selfCheckPassed = true;
                    logger.LogInformation("yt-dlp self-check passed (version {Version}) at {Path}.",
                        result.StdOut.Trim().Split('\n')[0], ResolvedExecutablePath);
                    return;
                }
                _selfCheckPassed = false;
                _selfCheckFailure = $"yt-dlp self-check failed (exit code {result.ExitCode}): {Tail(result.StdErr)}";
            }
            catch (SourceUnavailableException)
            {
                _selfCheckPassed = false;
                _selfCheckFailure = "yt-dlp self-check timed out or the process could not be started.";
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _selfCheckPassed = false;
                _selfCheckFailure = $"yt-dlp self-check failed: {exception.Message}";
            }
            throw new SourceUnavailableException(_selfCheckFailure);
        }
        finally
        {
            _selfCheckGate.Release();
        }
    }

    /// <summary>
    /// 抓取歌单（播放列表）元数据：--flat-playlist --dump-single-json 一次性输出整个歌单的 JSON。
    /// 返回歌单标题与条目列表；失败抛 <see cref="SourceUnavailableException"/>。
    /// </summary>
    public async Task<YtDlpPlaylist> GetPlaylistAsync(string playlistUrl, CancellationToken cancellationToken)
    {
        await EnsureAvailableAsync(cancellationToken);
        var args = new List<string>
        {
            playlistUrl,
            "--flat-playlist",
            "--dump-single-json",
            "--skip-download",
            "--no-warnings",
            "--ignore-errors"
        };
        AppendCommonArgs(args);
        var result = await RunProcessAsync(args, TimeSpan.FromSeconds(Math.Clamp(options.Value.YtDlp.SearchTimeoutSeconds, 30, 300)), cancellationToken);
        var firstLine = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (firstLine is null)
            throw new SourceUnavailableException(MapProcessError(result.StdErr));
        try
        {
            using var doc = JsonDocument.Parse(firstLine);
            var root = doc.RootElement;
            // yt-dlp 访问失败（网络/风控/超时）时 --dump-single-json 可能只输出字面量 null，
            // 对 Null 元素调用 TryGetProperty 会抛 InvalidOperationException → 500（2026-11-10 实测修复）。
            if (root.ValueKind != JsonValueKind.Object)
                throw new SourceUnavailableException(
                    "yt-dlp returned no playlist metadata; check network/proxy access to YouTube Music.");
            var title = GetString(root, "title") ?? "YouTube Music 歌单";
            var entries = new List<YtDlpEntry>();
            if (root.TryGetProperty("entries", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    var entry = ParseEntry(item.GetRawText());
                    if (entry is not null)
                        entries.Add(entry);
                }
            }
            if (entries.Count == 0)
                throw new SourceUnavailableException("The playlist is empty or could not be parsed.");
            return new YtDlpPlaylist(title.Trim(), entries);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // 平台返回的 JSON 形态不可预期时，统一降级为「音源不可用」而非 500。
            throw new SourceUnavailableException("The playlist metadata returned by yt-dlp could not be parsed.");
        }
    }

    /// <summary>追加歌单解析的代理、可选 cookies 与 JS 运行时配置。</summary>
    private void AppendCommonArgs(List<string> args)
    {
        // 代理（国内访问 YouTube 可能需要）：配置后所有 yt-dlp 调用统一走代理
        var proxy = options.Value.YtDlp.Proxy;
        if (!string.IsNullOrWhiteSpace(proxy))
            args.AddRange(["--proxy", proxy.Trim()]);
        var cookiesFile = options.Value.YtDlp.CookiesFile;
        if (!string.IsNullOrWhiteSpace(cookiesFile))
        {
            var resolved = Path.IsPathRooted(cookiesFile) ? cookiesFile : Path.GetFullPath(cookiesFile, environment.ContentRootPath);
            if (File.Exists(resolved))
                args.AddRange(["--cookies", resolved]);
            else
                logger.LogWarning("Configured yt-dlp cookies file was not found at {Path}; continuing without cookies.", resolved);
        }
        // YouTube 的 n-challenge/签名解密依赖外部 JS 运行时（exe 已内置 ejs 求解器，运行时需显式启用）。
        if (!string.IsNullOrWhiteSpace(options.Value.YtDlp.JsRuntimes))
            args.AddRange(["--js-runtimes", options.Value.YtDlp.JsRuntimes]);
    }

    /// <summary>运行 yt-dlp 子进程：参数列表传递（无 shell 注入面），stdout/stderr 全量捕获，取消/超时即杀进程。</summary>
    private async Task<YtDlpProcessResult> RunProcessAsync(
        IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken, bool acquireGate = true)
    {
        if (acquireGate)
            await _processGate.WaitAsync(cancellationToken);
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ResolvedExecutablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = startInfo };
            var stdOut = new StringBuilder();
            var stdErr = new StringBuilder();
            // 事件回调异步吸流，避免管道缓冲区写满导致子进程卡死。
            process.OutputDataReceived += (_, eventArgs) => { if (eventArgs.Data is not null) stdOut.AppendLine(eventArgs.Data); };
            process.ErrorDataReceived += (_, eventArgs) => { if (eventArgs.Data is not null) stdErr.AppendLine(eventArgs.Data); };
            try
            {
                if (!process.Start())
                    throw new SourceUnavailableException("The yt-dlp process could not be started.");
            }
            catch (Exception exception) when (exception is not SourceUnavailableException and not OperationCanceledException)
            {
                throw new SourceUnavailableException($"The yt-dlp process could not be started: {exception.Message}");
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                if (cancellationToken.IsCancellationRequested)
                    throw;
                throw new SourceUnavailableException($"yt-dlp did not finish within {(int)timeout.TotalSeconds}s.");
            }
            // WaitForExitAsync 返回后事件回调可能仍在排空，再等一次确保 stdout/stderr 捕获完整。
            try { process.WaitForExit(); } catch (Exception) { /* 进程已退出，忽略排空异常 */ }
            return new YtDlpProcessResult(process.ExitCode, stdOut.ToString(), stdErr.ToString());
        }
        finally
        {
            if (acquireGate)
                _processGate.Release();
        }
    }

    /// <summary>把 yt-dlp stderr 映射为脱敏的用户可读错误；识别 YouTube 风控场景并提示 cookies 配置。</summary>
    private static string MapProcessError(string stdErr)
    {
        if (stdErr.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase)
            || stdErr.Contains("HTTP Error 403", StringComparison.OrdinalIgnoreCase))
            return "The source platform rejected the request (anti-bot check). Configure SourceDownload:YtDlp:CookiesFile to continue.";
        if (stdErr.Contains("Video unavailable", StringComparison.OrdinalIgnoreCase)
            || stdErr.Contains("Private video", StringComparison.OrdinalIgnoreCase)
            || stdErr.Contains("not available", StringComparison.OrdinalIgnoreCase))
            return "The track is unavailable on the source platform.";
        var tail = Tail(stdErr);
        return string.IsNullOrWhiteSpace(tail)
            ? "The source download helper failed without an error message."
            : $"The source download helper failed: {tail}";
    }

    /// <summary>解析单行 JSON 为统一条目；无效条目跳过。</summary>
    private static YtDlpEntry? ParseEntry(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var id = GetString(root, "id");
            var title = GetString(root, "title");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
                return null;
            // 页面链接：完整模式给 webpage_url，flat 模式给 url（跳转 stub）。
            var pageUrl = GetString(root, "webpage_url") ?? GetString(root, "url");
            // 时长单位是秒（int 或 float 均可能出现）。
            long? durationMs = null;
            if (root.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number
                && duration.TryGetDouble(out var seconds))
                durationMs = (long)(seconds * 1000);
            // 封面：完整模式给 thumbnail 字符串；flat 模式只给 thumbnails 数组（取最后一个，通常分辨率最高）。
            var thumbnail = GetString(root, "thumbnail") ?? GetLastThumbnail(root);
            return new YtDlpEntry(
                id.Trim(),
                title.Trim(),
                Uploader: GetString(root, "uploader") ?? GetString(root, "channel"),
                durationMs,
                pageUrl,
                thumbnail,
                Artist: GetString(root, "artist"),
                Album: GetString(root, "album"),
                ReleaseYear: SourceReleaseYearParser.FromJson(root, "release_year", "release_date"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>从 thumbnails 数组取最后一个 URL（yt-dlp 按分辨率升序排列）。</summary>
    private static string? GetLastThumbnail(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("thumbnails", out var thumbnails)
            || thumbnails.ValueKind != JsonValueKind.Array)
            return null;
        string? last = null;
        foreach (var item in thumbnails.EnumerateArray())
        {
            var url = GetString(item, "url");
            if (!string.IsNullOrWhiteSpace(url))
                last = url;
        }
        return last;
    }

    /// <summary>取 stderr 的最后一行有效内容（截断 300 字符，避免错误信息过长）。</summary>
    private static string Tail(string stdErr)
    {
        var lines = stdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tail = lines.Length > 0 ? lines[^1] : string.Empty;
        return tail.Length > 300 ? tail[..300] : tail;
    }

    /// <summary>尽力杀死子进程树（超时/取消路径；失败仅忽略）。</summary>
    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception) { /* 进程可能已退出 */ }
    }

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    /// <summary>子进程运行结果快照。</summary>
    private sealed record YtDlpProcessResult(int ExitCode, string StdOut, string StdErr);

    /// <summary>释放信号量（DI 容器在进程关闭时调用）。</summary>
    public void Dispose()
    {
        _processGate.Dispose();
        _selfCheckGate.Dispose();
    }
}
