using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ArchiveLossless;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using ShineMusic.MediaTools.Testing;

internal static class ArchiveHttpRegressionChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("archive-http-regression-").FullName;
        try
        {
            var ffmpeg = FindTool("ffmpeg");
            var ffprobe = FindTool("ffprobe");
            var input = Path.Combine(root, "complete.flac");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var settings = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-nostdin", "-hide_banner", "-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=2:sample_rate=44100", "-c:a", "flac", input })
                settings.ArgumentList.Add(argument);
            using (var process = Process.Start(settings) ?? throw new InvalidOperationException("Could not start fixture encoder."))
            {
                var error = process.StandardError.ReadToEndAsync(deadline.Token);
                try { await process.WaitForExitAsync(deadline.Token); }
                catch
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                    throw;
                }
                if (process.ExitCode != 0) throw new InvalidOperationException(await error);
                await error;
            }
            var audio = await File.ReadAllBytesAsync(input, deadline.Token);
            using (var service = CreateService("complete", audio, audio))
                await MediaHttpChecks.RunAsync<IArchiveDownloadService>(service, app => app.MapArchiveDownloads(),
                    new DownloadRequest("synthetic-concert", "recording.flac"), audio);

            using (var service = CreateService("truncated", audio[..^32], audio))
            {
                try
                {
                    await service.DownloadAsync(new DownloadRequest("synthetic-concert", "recording.flac"), deadline.Token);
                    throw new InvalidOperationException("The truncated upstream file was published.");
                }
                catch (InvalidDataException) { }
                if (Directory.EnumerateFiles(Path.Combine(root, "truncated")).Any())
                    throw new InvalidOperationException("The rejected download left published or partial files.");
            }

            ArchiveDownloadService CreateService(string directory, byte[] response, byte[] original) => new(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Archive:DataDirectory"] = Path.Combine(root, directory),
                    ["Archive:FfmpegPath"] = ffmpeg,
                    ["Archive:FfprobePath"] = ffprobe
                }).Build(), new EnvironmentRoot(root), new Upstream(response, original));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string FindTool(string name)
    {
        var bin = Environment.GetEnvironmentVariable("SHINEMUSIC_TEST_FFMPEG_BIN");
        var configured = string.IsNullOrWhiteSpace(bin) ? name : Path.Combine(bin, OperatingSystem.IsWindows() ? name + ".exe" : name);
        return ToolLocator.Resolve(configured, AppContext.BaseDirectory);
    }

    private sealed class Upstream(byte[] response, byte[] original) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException();
            if (uri.Host != "archive.org") throw new InvalidOperationException("Unexpected upstream host.");
            HttpContent content;
            if (uri.AbsolutePath.StartsWith("/metadata/", StringComparison.Ordinal))
                content = new StringContent(JsonSerializer.Serialize(new
                {
                    metadata = new { mediatype = "etree", collection = "etree", publicdate = "2026-01-01", title = "Synthetic concert", creator = "Test artist" },
                    files = new[] { new { name = "recording.flac", source = "original", md5 = Convert.ToHexString(MD5.HashData(original)).ToLowerInvariant(), size = original.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), length = "2" } }
                }), Encoding.UTF8, "application/json");
            else if (uri.AbsolutePath == "/download/synthetic-concert/recording.flac") content = new ByteArrayContent(response);
            else throw new InvalidOperationException("Unexpected upstream resource.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class EnvironmentRoot(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "ArchiveLossless.RegressionTests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
