using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;

// Explicit opt-in probe. Default mode never loads application configuration or credentials.
if (args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("NeteaseProbe [--auth anonymous|saved] [--track-ids 5275429,66842,186016,347230] [--base-url http://127.0.0.1:3001] [--credential-content-root <API content root>] [--credential-directory data/netease-enhanced]");
    Console.WriteLine("saved requires an explicit content root and a nonempty saved credential. No cookie/URL is printed. Every selected track undergoes lossless-only full download and decode; exit 1 means at least one failed.");
    return 0;
}
var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is not ("--auth" or "--track-ids" or "--base-url" or "--credential-content-root" or "--credential-directory")
        || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !arguments.TryAdd(args[i], args[++i]))
    {
        Console.Error.WriteLine("Invalid or duplicate argument. Use --help.");
        return 2;
    }
}
var auth = arguments.GetValueOrDefault("--auth", "anonymous");
var ids = arguments.GetValueOrDefault("--track-ids", "5275429,66842,186016,347230").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
var options = new SourceDownloadOptions();
options.NeteaseEnhanced.Enabled = true;
options.NeteaseEnhanced.BaseUrl = arguments.GetValueOrDefault("--base-url", "http://127.0.0.1:3001");
options.NeteaseEnhanced.Cookie = "";
if (auth is not ("anonymous" or "saved") || ids.Length is 0 or > 20 || ids.Any(id => !long.TryParse(id, out var value) || value <= 0)
    || !options.NeteaseEnhanced.HasValidBaseUrl
    || auth == "saved" && !arguments.ContainsKey("--credential-content-root")
    || auth == "anonymous" && (arguments.ContainsKey("--credential-content-root") || arguments.ContainsKey("--credential-directory")))
{
    Console.Error.WriteLine("Invalid mode, track IDs, base URL, or credential options. saved requires --credential-content-root; anonymous forbids credential options.");
    return 2;
}
var root = FindRepositoryRoot();
var output = Path.Combine(root, "logs", "local", "netease-probe", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(output);
var report = new Dictionary<string, object?>
{
    ["startedAtUtc"] = DateTimeOffset.UtcNow, ["authentication"] = auth,
    ["scope"] = "production provider; lossless-only full download, identity metadata, ffprobe and full decode; no import; no URLs or credentials retained"
};
var results = new List<Dictionary<string, object?>>();
report["tracks"] = results;
var success = false;
var setupStage = "credential_setup";
try
{
    INeteaseCredentialStore? credentials = null;
    if (auth == "saved")
    {
        report["savedCredentialAvailable"] = false;
        var contentRoot = Path.GetFullPath(arguments["--credential-content-root"]);
        options.NeteaseEnhanced.CredentialDirectory = Path.GetFullPath(arguments.GetValueOrDefault("--credential-directory", "data/netease-enhanced"), contentRoot);
        credentials = new NeteaseEnhancedCredentialStore(Options.Create(options));
        // Fail explicitly; never silently convert saved mode to anonymous.
        using var credentialDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        if (string.IsNullOrWhiteSpace(await credentials.GetCookieAsync(credentialDeadline.Token)))
            throw new InvalidOperationException("Saved credential unavailable.");
        report["savedCredentialAvailable"] = true;
        setupStage = "account_status";
        using var account = new NeteaseEnhancedAccountService(
            new NeteaseEnhancedApiClient(new ProbeHttpFactory(), Options.Create(options), credentials), credentials);
        var status = await account.GetStatusAsync(credentialDeadline.Token);
        report["accountStatus"] = new { status.Configured, status.Authenticated };
        if (!status.Authenticated)
            throw new InvalidOperationException("Saved session is not authenticated.");
    }
    var provider = new NeteaseEnhancedSourceProvider(new ProbeHttpFactory(), Options.Create(options), credentials);
    foreach (var id in ids)
    {
        var result = new Dictionary<string, object?> { ["id"] = id, ["passed"] = false };
        results.Add(result);
        var stage = "detail";
        var audioPath = Path.Combine(output, id + ".flac");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var cancellation = deadline.Token;
            var track = await provider.GetTrackAsync(id, cancellation) ?? throw new InvalidOperationException("Track not found.");
            result["identity"] = new { track.Title, track.Artists, track.AlbumTitle, track.DurationMs };
            stage = "lossless_resolution";
            SourceDownloadInfo? candidate = null;
            await foreach (var resource in provider.ResolveDownloadCandidatesLazilyAsync(id, [AudioQualityLevel.Lossless], cancellation))
            {
                candidate = resource;
                break;
            }
            if (candidate is null || !candidate.IsLossless || !candidate.UseIsolatedDownloadClient || !PublicAudioHttpTransport.IsAllowedUri(candidate.DownloadUrl))
                throw new InvalidOperationException("No suitable isolated lossless resource.");
            result["resolution"] = new { candidate.Container, candidate.BitrateKbps, candidate.IsLossless, candidate.Quality };
            stage = "download";
            using var client = new HttpClient(PublicAudioHttpTransport.CreateHandler(allowAutoRedirect: true)) { Timeout = TimeSpan.FromMinutes(3) };
            using var response = await client.GetAsync(candidate.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellation);
            response.EnsureSuccessStatusCode();
            const long limit = 100L * 1024 * 1024;
            if (response.Content.Headers.ContentLength is > limit) throw new InvalidOperationException("File too large.");
            long bytes = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellation))
            await using (var target = File.Create(audioPath))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellation)) > 0)
                {
                    bytes += read;
                    if (bytes > limit) throw new InvalidOperationException("File too large.");
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellation);
                }
            }
            if (bytes == 0 || response.Content.Headers.ContentLength is { } expected && expected != bytes)
                throw new InvalidOperationException("Empty or incomplete file.");
            await using (var file = File.OpenRead(audioPath))
                result["download"] = new { bytes, sha256 = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation)) };
            stage = "ffprobe";
            var tools = Path.Combine(root, "ShineMusicApi", "tools", "ffmpeg", "bin");
            var probe = await RunAsync(Path.Combine(tools, "ffprobe.exe"), ["-v", "error", "-show_entries", "format=duration,bit_rate:stream=codec_type,codec_name,sample_rate,channels,bits_per_raw_sample", "-of", "json", audioPath], cancellation);
            if (probe.ExitCode != 0) throw new InvalidOperationException("ffprobe failed.");
            using var media = JsonDocument.Parse(probe.Output);
            var duration = double.Parse(media.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
            var audio = media.RootElement.GetProperty("streams").EnumerateArray().Where(x => x.GetProperty("codec_type").GetString() == "audio").ToArray();
            var durationMatches = track.DurationMs is > 0 && Math.Abs(duration - track.DurationMs.Value / 1000d) <= 5;
            if (!durationMatches || audio.Length != 1 || audio[0].GetProperty("codec_name").GetString() != "flac")
                throw new InvalidOperationException("Codec or full duration mismatch.");
            result["media"] = new { durationMatches, data = media.RootElement.Clone() };
            stage = "full_decode";
            var decode = await RunAsync(Path.Combine(tools, "ffmpeg.exe"), ["-v", "error", "-xerror", "-i", audioPath, "-map", "0:a:0", "-f", "null", "-"], cancellation);
            result["fullDecodeExit"] = decode.ExitCode;
            if (decode.ExitCode != 0) throw new InvalidOperationException("Decode failed.");
            result["passed"] = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            result["failure"] = new { stage, exceptionType = exception.GetType().Name };
        }
        finally
        {
            try { File.Delete(audioPath); result["temporaryAudioCleanup"] = true; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { result["temporaryAudioCleanup"] = false; result["passed"] = false; }
        }
    }
    success = results.All(result => result["passed"] is true);
}
catch (Exception exception) when (exception is not OutOfMemoryException)
{
    report["failure"] = new { stage = setupStage, exceptionType = exception.GetType().Name, reason = "Saved credential or authenticated session unavailable. Verify the API content root and ShineMusic account connection; no anonymous fallback was attempted." };
}
report["passed"] = success;
report["passedTracks"] = results.Count(result => result["passed"] is true);
report["requestedTracks"] = ids.Length;
report["completedAtUtc"] = DateTimeOffset.UtcNow;
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
var reportPath = Path.Combine(output, "report.json");
await File.WriteAllTextAsync(reportPath, json);
Console.WriteLine(json);
Console.WriteLine($"Report: {reportPath}");
return success ? 0 : 1;

static string FindRepositoryRoot()
{
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "services", "netease-enhanced", "UPSTREAM.json"))) return directory.FullName;
    throw new InvalidOperationException("Run this probe from the ShineMusic checkout.");
}

static async Task<(int ExitCode, string Output)> RunAsync(string executable, string[] arguments, CancellationToken cancellation)
{
    var settings = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (var argument in arguments) settings.ArgumentList.Add(argument);
    using var process = Process.Start(settings) ?? throw new InvalidOperationException("Could not start media tool.");
    var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
    var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
    try { await process.WaitForExitAsync(cancellation); }
    catch
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(CancellationToken.None);
        await Task.WhenAll(output, errors);
        throw;
    }
    await errors;
    return (process.ExitCode, await output);
}

sealed class ProbeHttpFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
}
