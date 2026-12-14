using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JamendoLossless;
public sealed class JamendoService : IJamendoService, IDisposable
{
    private const long Limit = 512L * 1024 * 1024;
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _slots = new(2);
    private readonly string _data, _ffprobe, _ffmpeg;
    public JamendoService(IConfiguration configuration, IHostEnvironment environment)
    {
        _data = Path.GetFullPath(configuration["Jamendo:DataDirectory"] ?? Path.Combine(environment.ContentRootPath, "data"));
        Directory.CreateDirectory(_data);
        _ffprobe = configuration["Jamendo:FfprobePath"] ?? FindTool("ffprobe", environment.ContentRootPath);
        _ffmpeg = configuration["Jamendo:FfmpegPath"] ?? FindTool("ffmpeg", environment.ContentRootPath);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ShineMusic-JamendoLossless/1.0");
    }

    public async Task<JamendoTrack[]> SearchAsync(string query, int limit, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 150 || query.Any(char.IsControl) || limit is < 1 or > 25) throw new ArgumentException();
        using var document = await MetadataAsync("/api/search", "?query=" + Uri.EscapeDataString(query) + "&type=track&limit=" + limit + "&identities=www&offset=0", token);
        return document.RootElement.EnumerateArray().Where(x => Text(x, "type") == "track").Select(ParseTrack).ToArray();
    }

    public async Task<JamendoTrack> GetTrackAsync(long id, CancellationToken token)
    {
        ValidateId(id);
        using var document = await MetadataAsync("/api/tracks", "?id%5B%5D=" + id.ToString(CultureInfo.InvariantCulture), token);
        var rows = document.RootElement.EnumerateArray().ToArray();
        if (rows.Length != 1 || Number(rows[0], "id") != id) throw new KeyNotFoundException();
        var result = ParseTrack(rows[0]);
        using var artist = await MetadataAsync("/api/artists", "?id%5B%5D=" + result.ArtistId.ToString(CultureInfo.InvariantCulture), token);
        if (artist.RootElement.GetArrayLength() > 0 && Number(artist.RootElement[0], "id") == result.ArtistId)
            result = result with { Artist = Text(artist.RootElement[0], "name") };
        return result;
    }

    public async Task<DownloadResult> DownloadAsync(long trackId, CancellationToken cancellationToken)
    {
        ValidateId(trackId);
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
            var track = await GetTrackAsync(trackId, token);
            if (!track.Available || !track.Downloadable || !IsLicense(track.LicenseUrl) || track.DurationSeconds <= 0) throw new KeyNotFoundException();
            using var response = await GetAsync(new Uri($"https://prod-1.storage.jamendo.com/download/track/{trackId.ToString(CultureInfo.InvariantCulture)}/flac/"), null, token);
            response.EnsureSuccessStatusCode();
            var expected = response.Content.Headers.ContentLength;
            if (expected is <= 0 or > Limit) throw new InvalidDataException();
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                await CopyLimitedAsync(source, target, Limit, token);
            var bytes = new FileInfo(partial).Length;
            if (bytes == 0 || expected is { } count && count != bytes) throw new InvalidDataException();
            string sha256;
            await using (var input = File.OpenRead(partial)) sha256 = Convert.ToHexString(await SHA256.HashDataAsync(input, token)).ToLowerInvariant();
            using var media = JsonDocument.Parse(await RunAsync(_ffprobe, ["-v", "error", "-show_entries", "format=duration:stream=codec_type,codec_name,sample_rate,channels,bits_per_raw_sample", "-of", "json", partial], token));
            var streams = media.RootElement.GetProperty("streams").EnumerateArray().Where(x => Text(x, "codec_type") == "audio").ToArray();
            if (streams.Length != 1 || Text(streams[0], "codec_name") != "flac"
                || !int.TryParse(Text(streams[0], "sample_rate"), out var sampleRate) || sampleRate < 8000
                || !int.TryParse(Text(streams[0], "channels"), out var channels) || channels < 1
                || !int.TryParse(Text(streams[0], "bits_per_raw_sample"), out var bits) || bits < 8
                || !double.TryParse(Text(media.RootElement.GetProperty("format"), "duration"), CultureInfo.InvariantCulture, out var duration)
                || !double.IsFinite(duration) || duration <= 0 || Math.Abs(track.DurationSeconds - duration) > 5) throw new InvalidDataException();
            await RunAsync(_ffmpeg, ["-v", "error", "-xerror", "-i", partial, "-map", "0:a:0", "-f", "null", "-"], token);
            var result = new DownloadResult(id, track, bytes, sha256, "flac", sampleRate, channels, bits, duration, DateTimeOffset.UtcNow, $"/downloads/{id}/file");
            File.Move(partial, destination);
            await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(result), token);
            published = true;
            return result;
        }
        finally
        {
            try { File.Delete(partial); if (!published) { File.Delete(destination); File.Delete(manifest); } }
            finally { _slots.Release(); }
        }
    }

    public DownloadResult? Find(string id)
    {
        if (!IsId(id) || !File.Exists(FilePath(id))) return null;
        var manifest = Path.Combine(_data, id + ".json");
        if (!File.Exists(manifest)) return null;
        var result = JsonSerializer.Deserialize<DownloadResult>(File.ReadAllText(manifest));
        return result is { Codec: "flac" } && result.Id == id ? result : null;
    }
    public string FilePath(string id) => IsId(id) ? Path.Combine(_data, id + ".flac") : throw new ArgumentException();

    private async Task<JsonDocument> MetadataAsync(string path, string query, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var random = "0." + RandomNumberGenerator.GetInt32(100000000, 999999999).ToString(CultureInfo.InvariantCulture);
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(path + random))).ToLowerInvariant();
        using var response = await GetAsync(new Uri("https://www.jamendo.com" + path + query), "$" + hash + "*" + random + "~", deadline.Token);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(source, buffer, 8 * 1024 * 1024, deadline.Token);
        return JsonDocument.Parse(buffer.ToArray());
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, string? jamCall, CancellationToken token)
    {
        for (var redirects = 0; redirects < 6; redirects++)
        {
            if (uri.Scheme != "https" || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)
                || !(uri.Host == "jamendo.com" || uri.Host.EndsWith(".jamendo.com", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (jamCall is not null) request.Headers.Add("X-Jam-Call", jamCall);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw new HttpRequestException();
            uri = new Uri(uri, location);
        }
        throw new HttpRequestException();
    }

    private static JamendoTrack ParseTrack(JsonElement row)
    {
        var available = row.TryGetProperty("status", out var status) && status.TryGetProperty("available", out var availability) && availability.ValueKind == JsonValueKind.True;
        var downloadable = Text(row, "isDownloadable") == "1";
        var artist = row.TryGetProperty("artist", out var artistRow) ? Text(artistRow, "name") : "";
        var album = row.TryGetProperty("album", out var albumRow) ? Text(albumRow, "name") : "";
        var terms = row.TryGetProperty("licenseCC", out var license) && license.ValueKind == JsonValueKind.Array ? license.EnumerateArray().Select(x => x.ToString()).ToArray() : [];
        var artistId = Number(row, "artistId");
        if (artistId == 0 && row.TryGetProperty("artist", out artistRow)) artistId = Number(artistRow, "id");
        return new JamendoTrack(Number(row, "id"), Text(row, "name"), artistId, artist, album, Number(row, "duration"), available, downloadable, Text(row, "licenseCCUrl"), terms);
    }
    private static bool IsLicense(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host == "creativecommons.org" && uri.AbsolutePath.StartsWith("/licenses/", StringComparison.Ordinal) && uri.Scheme is "https" or "http";
    private static void ValidateId(long id) { if (id is <= 0 or > 999999999) throw new ArgumentException(); }
    private static bool IsId(string? id) => id is not null && Regex.IsMatch(id, "^[a-f0-9]{32}$", RegexOptions.CultureInvariant);
    private static string Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString() : "";
    private static long Number(JsonElement row, string name) => long.TryParse(Text(row, name), out var value) ? value : 0;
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

    private static string FindTool(string tool, string contentRoot)
    {
        if (OperatingSystem.IsWindows())
            for (var directory = new DirectoryInfo(contentRoot); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "ShineMusicApi", "tools", "ffmpeg", "bin", tool + ".exe");
                if (File.Exists(candidate)) return candidate;
            }
        return tool;
    }


    public void Dispose() { _http.Dispose(); _slots.Dispose(); }
}
