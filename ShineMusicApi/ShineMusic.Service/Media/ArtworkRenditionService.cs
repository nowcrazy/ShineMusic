using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service.Application;

namespace ShineMusic.Service.Media;

/// <summary>Encodes one bounded artwork rendition. Paths are supplied by the trusted storage service.</summary>
public interface IArtworkRenditionEncoder
{
    Task EncodeAsync(string source, string destination, int size, CancellationToken cancellationToken);
}

public sealed class FfmpegArtworkRenditionEncoder(IOptions<FfmpegOptions> options) : IArtworkRenditionEncoder
{
    public async Task EncodeAsync(string source, string destination, int size, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(options.Value.ExecutablePath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string[] arguments = ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-threads", "1",
            "-i", source, "-frames:v", "1", "-vf", $"scale=w='min({size},iw)':h='min({size},ih)':force_original_aspect_ratio=decrease",
            "-q:v", "4", "-f", "image2", "-c:v", "mjpeg", destination];
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("Artwork encoder did not start.");
        // Drain both pipes even on cancellation; the finally block stops the process first.
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdout, stderr);
            if (process.ExitCode != 0) throw new IOException("Artwork encoder failed.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            await Task.WhenAll(stdout, stderr);
        }
    }
}

/// <summary>Small JPEGs for list/grid covers. Call only after the original artwork visibility check.</summary>
public sealed class ArtworkRenditionService(
    LibraryStoragePaths storage,
    IArtworkRenditionEncoder encoder,
    ILogger<ArtworkRenditionService> logger) : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Task<ArtworkReadUseCase.Result?>>> _inflight = new();
    private readonly SemaphoreSlim _slots = new(2);

    public void Dispose() => _slots.Dispose();

    public async Task<ArtworkReadUseCase.Result> ResolveAsync(
        ArtworkReadUseCase.Result original, int? size, CancellationToken cancellationToken)
    {
        if (size is not (96 or 320 or 640)) return original;
        cancellationToken.ThrowIfCancellationRequested();
        string key;
        long length, modified;
        try
        {
            var source = new FileInfo(original.FilePath);
            length = source.Length; modified = source.LastWriteTimeUtc.Ticks;
            key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"v1|{source.FullName}|{length}|{modified}|{size}"))).ToLowerInvariant();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return original; }
        if (!storage.TryResolve($"artwork-renditions/{key[..2]}/{key}.jpg", out var target)) return original;
        if (IsComplete(target)) return new(target, "image/jpeg");

        var work = _inflight.GetOrAdd(key, _ => new Lazy<Task<ArtworkReadUseCase.Result?>>(
            () => GenerateAsync(original, target, size.Value, length, modified)));
        var task = work.Value;
        // A disconnected caller must not cancel the rendition shared by another request.
        _ = task.ContinueWith(_ => _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<ArtworkReadUseCase.Result?>>>(key, work)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await task.WaitAsync(cancellationToken) ?? original;
    }

    private async Task<ArtworkReadUseCase.Result?> GenerateAsync(
        ArtworkReadUseCase.Result original, string target, int size, long length, long modified)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var temporary = target + $".{Guid.NewGuid():N}.tmp";
        var acquired = false;
        try
        {
            await _slots.WaitAsync(timeout.Token);
            acquired = true;
            if (IsComplete(target)) return new(target, "image/jpeg");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await encoder.EncodeAsync(original.FilePath, temporary, size, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            var source = new FileInfo(original.FilePath);
            if (source.Length != length || source.LastWriteTimeUtc.Ticks != modified || !IsComplete(temporary)) return null;
            // Only finished files become visible. Other server instances may have won the same race.
            try { File.Move(temporary, target, overwrite: false); }
            catch (IOException) when (IsComplete(target)) { }
            return new(target, "image/jpeg");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            logger.LogDebug("Artwork rendition unavailable ({Reason}); serving the original cover.", error.GetType().Name);
            return null;
        }
        finally
        {
            if (acquired) _slots.Release();
            try { File.Delete(temporary); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool IsComplete(string path)
    {
        try { return new FileInfo(path) is { Exists: true, Length: > 0 }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
