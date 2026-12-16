using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using JamendoLossless;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

var bin = Environment.GetEnvironmentVariable("SHINEMUSIC_TEST_FFMPEG_BIN");
if (string.IsNullOrWhiteSpace(bin))
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
        var candidate = Path.Combine(directory.FullName, "ShineMusicApi", "tools", "ffmpeg", "bin");
        if (File.Exists(Path.Combine(candidate, Executable("ffmpeg")))) { bin = candidate; break; }
    }
var ffmpeg = string.IsNullOrWhiteSpace(bin) ? Executable("ffmpeg") : Path.Combine(bin, Executable("ffmpeg"));
var ffprobe = string.IsNullOrWhiteSpace(bin) ? Executable("ffprobe") : Path.Combine(bin, Executable("ffprobe"));
var root = Path.Combine(Path.GetTempPath(), "jamendo-integrity-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var failures = new List<string>();
var checks = 0;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
try
{
    checks++;
    ShineMusic.MediaTools.Testing.ToolLocatorChecks.Run(ToolLocator.Resolve);
    Console.WriteLine("PASS shared tool permission and candidate rules");
    foreach (var bits in new[] { 16, 24 })
    {
        var path = Path.Combine(root, $"complete-{bits}.flac");
        await RunAsync(ffmpeg, ["-nostdin", "-hide_banner", "-v", "error", "-y", "-f", "lavfi", "-i",
            "sine=frequency=440:duration=10:sample_rate=44100", "-ac", "2", "-c:a", "flac", "-sample_fmt",
            bits == 16 ? "s16" : "s32", "-bits_per_raw_sample", bits.ToString(CultureInfo.InvariantCulture), path], deadline.Token);
        var complete = await File.ReadAllBytesAsync(path, deadline.Token);
        if (bits == 16)
        {
            await CheckCancellationAsync(complete);
            checks++;
            using var httpService = new JamendoService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jamendo:DataDirectory"] = Path.Combine(root, "http"),
                ["Jamendo:FfmpegPath"] = ffmpeg,
                ["Jamendo:FfprobePath"] = ffprobe
            }).Build(), new TestEnvironment(root), new Upstream(complete, true, null));
            await ShineMusic.MediaTools.Testing.MediaHttpChecks.RunAsync<IJamendoService>(httpService,
                app => app.MapJamendoDownloads(), new DownloadRequest(1), complete);
            Console.WriteLine("PASS simulated upstream through HTTP download and verified Range");
        }
        using var packets = JsonDocument.Parse(await RunAsync(ffprobe,
            ["-v", "error", "-show_packets", "-show_entries", "packet=pts_time,pos,size", "-of", "json", path], deadline.Token));
        var last = packets.RootElement.GetProperty("packets").EnumerateArray()
            .Last(packet => double.Parse(packet.GetProperty("pts_time").GetString()!, CultureInfo.InvariantCulture) < 2);
        var end = int.Parse(last.GetProperty("pos").GetString()!, CultureInfo.InvariantCulture)
            + int.Parse(last.GetProperty("size").GetString()!, CultureInfo.InvariantCulture);
        var truncated = complete[..end];
        var truncatedPath = Path.Combine(root, $"truncated-{bits}.flac");
        await File.WriteAllBytesAsync(truncatedPath, truncated, deadline.Token);
        // Establish the original bug: clean frame-boundary EOF passes the old decoder-only gate.
        await RunAsync(ffmpeg, ["-v", "error", "-xerror", "-i", truncatedPath, "-map", "0:a:0", "-f", "null", "-"], deadline.Token);

        await CheckAsync($"{bits}-bit complete", complete, accept: true);
        await CheckAsync($"{bits}-bit complete without response length", complete, accept: true, includeLength: false);
        await CheckAsync($"{bits}-bit frame-boundary truncation with matching response length", truncated, accept: false);
        await CheckAsync($"{bits}-bit frame-boundary truncation without response length", truncated, accept: false, includeLength: false);
        await CheckAsync($"{bits}-bit response length mismatch", complete, accept: false, length: complete.Length + 1L);

        var badMd5 = complete.ToArray();
        badMd5[26] ^= 1;
        await CheckAsync($"{bits}-bit PCM checksum mismatch", badMd5, accept: false);
        var badCount = complete.ToArray();
        badCount[25] ^= 1;
        await CheckAsync($"{bits}-bit sample count mismatch", badCount, accept: false);
        var noMd5 = complete.ToArray();
        noMd5.AsSpan(26, 16).Clear();
        await CheckAsync($"{bits}-bit complete with unspecified MD5", noMd5, accept: true);
        var noMd5Truncated = truncated.ToArray();
        noMd5Truncated.AsSpan(26, 16).Clear();
        await CheckAsync($"{bits}-bit truncation with unspecified MD5", noMd5Truncated, accept: false);
        var noCount = complete.ToArray();
        noCount[21] &= 0xf0;
        noCount.AsSpan(22, 4).Clear();
        await CheckAsync($"{bits}-bit unspecified sample count", noCount, accept: false);
    }
}
finally { Directory.Delete(root, recursive: true); }
Console.WriteLine($"Jamendo FLAC integrity: {checks - failures.Count}/{checks} passed.");
foreach (var failure in failures) Console.Error.WriteLine(failure);
return failures.Count == 0 ? 0 : 1;

async Task CheckCancellationAsync(byte[] complete)
{
    var data = Path.Combine(root, "cancellation");
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Jamendo:DataDirectory"] = data,
        ["Jamendo:FfmpegPath"] = ffmpeg,
        ["Jamendo:FfprobePath"] = ffprobe
    }).Build();
    using var body = new StalledDownloadStream();
    using var service = new JamendoService(configuration, new TestEnvironment(root), new Upstream(complete, true, null, body));
    var slots = (SemaphoreSlim)(typeof(JamendoService).GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(service)
        ?? throw new InvalidOperationException("download semaphore not found"));

    checks++;
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await service.DownloadAsync(1, cancelled.Token);
                throw new InvalidOperationException("pre-cancelled download completed");
            }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        }
    }
    if (slots.CurrentCount != 2 || body.ReadStarted.Task.IsCompleted || Directory.EnumerateFiles(data).Any())
        throw new InvalidOperationException("pre-cancellation changed download slots or started upstream I/O");
    Console.WriteLine("PASS pre-cancellation preserves both download slots");

    checks++;
    using (var cancellation = new CancellationTokenSource())
    {
        var running = service.DownloadAsync(1, cancellation.Token);
        try
        {
            await body.ReadStarted.Task.WaitAsync(deadline.Token);
            if (!Directory.EnumerateFiles(data, "*.part").Any())
                throw new InvalidOperationException("cancellation fixture never opened a partial download");
            cancellation.Cancel();
            try
            {
                await running.WaitAsync(deadline.Token);
                throw new InvalidOperationException("cancelled body download completed");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        finally
        {
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }
    if (slots.CurrentCount != 2 || !body.Disposed || Directory.EnumerateFiles(data).Any())
        throw new InvalidOperationException("body cancellation leaked a slot, stream, or unpublished file");
    var recovered = await service.DownloadAsync(1, deadline.Token);
    if (slots.CurrentCount != 2 || service.Find(recovered.Id) is null
        || !(await File.ReadAllBytesAsync(service.FilePath(recovered.Id), deadline.Token)).SequenceEqual(complete))
        throw new InvalidOperationException("service could not publish a complete download after cancellation");
    Console.WriteLine("PASS cancellation during body read cleans files, closes stream and restores download slots");
}

async Task CheckAsync(string name, byte[] content, bool accept, bool includeLength = true, long? length = null)
{
    checks++;
    var data = Path.Combine(root, checks.ToString(CultureInfo.InvariantCulture));
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Jamendo:DataDirectory"] = data,
        ["Jamendo:FfmpegPath"] = ffmpeg,
        ["Jamendo:FfprobePath"] = ffprobe
    }).Build();
    using var service = new JamendoService(configuration, new TestEnvironment(root), new Upstream(content, includeLength, length));
    try
    {
        var result = await service.DownloadAsync(1, deadline.Token);
        if (!accept) throw new Exception("incomplete or unverifiable audio was published");
        if (service.Find(result.Id) is null || !(await File.ReadAllBytesAsync(service.FilePath(result.Id), deadline.Token)).SequenceEqual(content))
            throw new Exception("the complete file was not published intact");
        Console.WriteLine("PASS " + name);
    }
    catch (InvalidDataException) when (!accept)
    {
        if (Directory.EnumerateFiles(data).Any()) failures.Add("FAIL " + name + ": rejected download left published or partial files");
        else Console.WriteLine("PASS " + name);
    }
    catch (Exception error)
    {
        failures.Add("FAIL " + name + ": " + error.Message);
    }
}

static string Executable(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;
static async Task<string> RunAsync(string executable, string[] arguments, CancellationToken token)
{
    var settings = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var argument in arguments) settings.ArgumentList.Add(argument);
    using var process = Process.Start(settings) ?? throw new InvalidOperationException();
    var output = process.StandardOutput.ReadToEndAsync(token);
    var errors = process.StandardError.ReadToEndAsync(token);
    try { await process.WaitForExitAsync(token); }
    catch
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(CancellationToken.None);
        throw;
    }
    var error = await errors;
    if (process.ExitCode != 0) throw new Exception("Fixture tool failed: " + error);
    return await output;
}

sealed class Upstream(byte[] audio, bool includeLength, long? length, Stream? firstDownloadBody = null) : HttpMessageHandler
{
    private Stream? _firstDownloadBody = firstDownloadBody;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpContent content = request.RequestUri!.AbsolutePath switch
        {
            "/api/tracks" => new StringContent("""[{"id":1,"name":"Fixture","artistId":2,"duration":10,"status":{"available":true},"isDownloadable":"1","licenseCCUrl":"https://creativecommons.org/licenses/by/4.0/"}]""", Encoding.UTF8, "application/json"),
            "/api/artists" => new StringContent("[]", Encoding.UTF8, "application/json"),
            "/download/track/1/flac/" => Interlocked.Exchange(ref _firstDownloadBody, null) is { } stream
                ? new StreamContent(stream) : new AudioContent(audio, includeLength, length),
            _ => throw new Exception("Unexpected upstream URI: " + request.RequestUri)
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}

sealed class StalledDownloadStream : Stream
{
    public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Disposed { get; private set; }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ReadStarted.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return 0;
    }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        Disposed = true;
        base.Dispose(disposing);
    }
}

sealed class AudioContent(byte[] bytes, bool includeLength, long? length) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
    protected override bool TryComputeLength(out long value) { value = length ?? bytes.Length; return includeLength; }
}

sealed class TestEnvironment(string root) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Tests";
    public string ApplicationName { get; set; } = "JamendoLossless.IntegrityTests";
    public string ContentRootPath { get; set; } = root;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
