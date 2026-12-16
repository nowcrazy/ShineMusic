using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArchiveLossless;

public sealed class ArchiveDownloadService : IArchiveDownloadService, IDisposable
{
    private const long MaxBytes = 512L * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots = new(2, 2);
    private readonly string _data;
    private readonly string _ffprobe;
    private readonly string _ffmpeg;

    public ArchiveDownloadService(IConfiguration configuration, IHostEnvironment environment)
        : this(configuration, environment, new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    internal ArchiveDownloadService(IConfiguration configuration, IHostEnvironment environment, HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _data = Path.GetFullPath(configuration["Archive:DataDirectory"] ?? Path.Combine(environment.ContentRootPath, "data"));
        Directory.CreateDirectory(_data);
        _ffprobe = ToolLocator.Resolve(configuration["Archive:FfprobePath"] ?? "ffprobe", environment.ContentRootPath);
        _ffmpeg = ToolLocator.Resolve(configuration["Archive:FfmpegPath"] ?? "ffmpeg", environment.ContentRootPath);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ShineMusic-ArchiveLossless/1.0");
    }

    public async Task<ArchiveItem> GetItemAsync(string identifier, CancellationToken cancellationToken)
    {
        ValidateIdentifier(identifier);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await GetAsync(new Uri($"https://archive.org/metadata/{Uri.EscapeDataString(identifier)}"), deadline.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new KeyNotFoundException();
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024) throw new InvalidDataException();
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(stream, buffer, 8 * 1024 * 1024, deadline.Token);
        using var json = JsonDocument.Parse(buffer.ToArray());
        var root = json.RootElement;
        if (!root.TryGetProperty("metadata", out var metadata) || Text(metadata, "mediatype") != "etree"
            || !Text(metadata, "collection").Split("; ").Contains("etree", StringComparer.OrdinalIgnoreCase)
            || Text(metadata, "publicdate").Length == 0 || IsTrue(root, "is_dark") || IsTrue(metadata, "access-restricted-item"))
            throw new KeyNotFoundException();
        var files = new List<ArchiveFile>();
        if (root.TryGetProperty("files", out var entries))
        {
            foreach (var file in entries.EnumerateArray())
            {
                var name = Text(file, "name");
                var md5 = Text(file, "md5");
                if (!IsFileName(name) || !name.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)
                    || Text(file, "source") != "original" || IsTrue(file, "private")
                    || !Regex.IsMatch(md5, "^[a-fA-F0-9]{32}$", RegexOptions.CultureInvariant)
                    || !long.TryParse(Text(file, "size"), out var size) || size is <= 0 or > MaxBytes) continue;
                double? seconds = double.TryParse(Text(file, "length"), CultureInfo.InvariantCulture, out var measured) && double.IsFinite(measured) && measured > 0 ? measured : null;
                files.Add(new ArchiveFile(name, Text(file, "title"), size, md5.ToLowerInvariant(), seconds));
            }
        }
        return new ArchiveItem(identifier, Text(metadata, "title"), Text(metadata, "creator"), Text(metadata, "source"), Text(metadata, "lineage"), files.ToArray());
    }

    public async Task<ArchiveSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 150 || query.Any(char.IsControl) || limit is < 1 or > 25) throw new ArgumentException();
        // Quoted, escaped literal: never permit the caller to alter collection/type filters.
        var literal = query.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        var search = "collection:etree AND mediatype:etree AND format:Flac AND \"" + literal + "\"";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await GetAsync(new Uri("https://archive.org/advancedsearch.php?q=" + Uri.EscapeDataString(search) + "&fl[]=identifier&fl[]=title&fl[]=creator&fl[]=date&rows=" + limit.ToString(CultureInfo.InvariantCulture) + "&output=json"), deadline.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(stream, buffer, 1024 * 1024, deadline.Token);
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.GetProperty("response").GetProperty("docs").EnumerateArray()
            .Select(x => new ArchiveSearchResult(Text(x, "identifier"), Text(x, "title"), Text(x, "creator"), Text(x, "date"))).ToArray();
    }

    public async Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken)
    {
        if (request is null || !IsFileName(request.FileName)) throw new ArgumentException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        await _slots.WaitAsync(token);
        var id = Guid.NewGuid().ToString("N");
        var partial = Path.Combine(_data, id + ".part");
        var destination = FilePath(id);
        var manifest = Path.Combine(_data, id + ".json");
        var published = false;
        try
        {
            var item = await GetItemAsync(request.Identifier, token);
            var file = item.Files.SingleOrDefault(x => x.FileName == request.FileName) ?? throw new KeyNotFoundException();
            using var response = await GetAsync(new Uri($"https://archive.org/download/{Uri.EscapeDataString(request.Identifier)}/{Uri.EscapeDataString(file.FileName)}"), token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != file.Bytes) throw new InvalidDataException();
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                await CopyLimitedAsync(source, target, file.Bytes, token);
            if (new FileInfo(partial).Length != file.Bytes) throw new InvalidDataException();
            string md5;
            string sha256;
            await using (var input = File.OpenRead(partial)) md5 = Convert.ToHexString(await MD5.HashDataAsync(input, token)).ToLowerInvariant();
            if (!string.Equals(md5, file.Md5, StringComparison.Ordinal)) throw new InvalidDataException();
            await using (var input = File.OpenRead(partial)) sha256 = Convert.ToHexString(await SHA256.HashDataAsync(input, token)).ToLowerInvariant();
            var probe = await RunAsync(_ffprobe, ["-v", "error", "-show_entries", "format=duration:stream=codec_type,codec_name,sample_rate,channels,bits_per_raw_sample", "-of", "json", partial], token);
            using var media = JsonDocument.Parse(probe);
            var streams = media.RootElement.GetProperty("streams").EnumerateArray().Where(x => Text(x, "codec_type") == "audio").ToArray();
            if (streams.Length != 1 || Text(streams[0], "codec_name") != "flac"
                || !int.TryParse(Text(streams[0], "sample_rate"), out var sampleRate) || sampleRate < 8000
                || !int.TryParse(Text(streams[0], "channels"), out var channels) || channels < 1
                || !int.TryParse(Text(streams[0], "bits_per_raw_sample"), out var bits) || bits < 8
                || !double.TryParse(Text(media.RootElement.GetProperty("format"), "duration"), CultureInfo.InvariantCulture, out var duration) || !double.IsFinite(duration) || duration <= 0)
                throw new InvalidDataException();
            if (file.DurationSeconds is { } expectedDuration && Math.Abs(expectedDuration - duration) > 5) throw new InvalidDataException();
            await RunAsync(_ffmpeg, ["-v", "error", "-xerror", "-i", partial, "-map", "0:a:0", "-f", "null", "-"], token);
            var result = new DownloadResult(id, item.Identifier, file.FileName, file.Bytes, sha256, md5, "flac", sampleRate, channels, bits, duration, DateTimeOffset.UtcNow, $"/downloads/{id}/file");
            File.Move(partial, destination);
            await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(result), token);
            published = true;
            return result;
        }
        finally
        {
            try { CleanupFiles(partial, destination, manifest, published); }
            finally { _slots.Release(); }
        }
    }

    private static void CleanupFiles(string partial, string destination, string manifest, bool published)
    {
        try { File.Delete(partial); }
        finally
        {
            if (!published)
            {
                try { File.Delete(destination); }
                finally { File.Delete(manifest); }
            }
        }
    }

    public DownloadResult? Find(string id)
    {
        if (!IsId(id) || !File.Exists(FilePath(id))) return null;
        var path = Path.Combine(_data, id + ".json");
        if (!File.Exists(path)) return null;
        var result = JsonSerializer.Deserialize<DownloadResult>(File.ReadAllText(path));
        return result is { Codec: "flac" } && result.Id == id ? result : null;
    }

    public string FilePath(string id) => IsId(id) ? Path.Combine(_data, id + ".flac") : throw new ArgumentException();

    private async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken token)
    {
        for (var redirects = 0; redirects < 6; redirects++)
        {
            // The caller cannot choose a host; Archive's download redirect stays on its own CDN.
            if (uri.Scheme != "https" || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)
                || !(uri.Host == "archive.org" || uri.Host.EndsWith(".archive.org", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException();
            var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var next = response.Headers.Location;
            response.Dispose();
            if (next is null) throw new HttpRequestException();
            uri = new Uri(uri, next);
        }
        throw new HttpRequestException();
    }

    private static async Task CopyLimitedAsync(Stream source, Stream target, long limit, CancellationToken token)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, token)) > 0)
        {
            total += read;
            if (total > limit) throw new InvalidDataException();
            await target.WriteAsync(buffer.AsMemory(0, read), token);
        }
    }

    private static async Task<string> RunAsync(string executable, string[] arguments, CancellationToken token)
    {
        var settings = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) settings.ArgumentList.Add(argument);
        using var process = Process.Start(settings) ?? throw new InvalidOperationException();
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        try { await process.WaitForExitAsync(token); }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        await errors;
        if (process.ExitCode != 0) throw new InvalidDataException();
        return await output;
    }

    private static void ValidateIdentifier(string value)
    {
        if (value is null || !Regex.IsMatch(value, "^[A-Za-z0-9][A-Za-z0-9_.-]{0,199}$", RegexOptions.CultureInvariant)) throw new ArgumentException();
    }
    private static bool IsFileName(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 240 && value != "." && value != ".." && !value.Any(c => c is '/' or '\\' || char.IsControl(c));
    private static bool IsId(string? value) => value is not null && Regex.IsMatch(value, "^[a-f0-9]{32}$", RegexOptions.CultureInvariant);
    private static bool IsTrue(JsonElement element, string name) => Text(element, name).Equals("true", StringComparison.OrdinalIgnoreCase) || Text(element, name) == "1";
    private static string Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ValueKind == JsonValueKind.Array ? string.Join("; ", value.EnumerateArray().Select(x => x.ToString())) : value.ToString() : "";
    public void Dispose() { _http.Dispose(); _slots.Dispose(); }
}
