using System.ComponentModel;
using System.Diagnostics;
using ShineMusic.Model.Options;
using ShineMusic.Service;

// Shared by the two optional probes only. Do not load API settings or account data here.
internal sealed record ProbeMediaTools(string Root, FfmpegOptions Options)
{
    internal static ProbeMediaTools? Locate()
    {
        var root = MediaToolLocator.FindRepositoryRoot(Environment.CurrentDirectory)
            ?? MediaToolLocator.FindRepositoryRoot(AppContext.BaseDirectory);
        if (root is null)
        {
            Console.Error.WriteLine("Run from a ShineMusic checkout containing ShineMusicApi/ShineMusic.slnx.");
            return null;
        }
        var options = new FfmpegOptions
        {
            ExecutablePath = Environment.GetEnvironmentVariable("Ffmpeg__ExecutablePath") ?? "ffmpeg",
            ProbeExecutablePath = Environment.GetEnvironmentVariable("Ffmpeg__ProbeExecutablePath") ?? "ffprobe",
            TimeoutMinutes = 2
        };
        new MediaToolLocator(Path.Combine(root, "ShineMusicApi", "ShineMusic.Api")).ConfigureFfmpeg(options);
        if (MediaToolLocator.CanExecute(options.ExecutablePath) && MediaToolLocator.CanExecute(options.ProbeExecutablePath))
            return new ProbeMediaTools(root, options);

        Console.Error.WriteLine("Install executable ffmpeg and ffprobe on PATH or set Ffmpeg__ExecutablePath and Ffmpeg__ProbeExecutablePath.");
        return null;
    }

    internal static async Task<int> CheckAsync()
    {
        var tools = Locate();
        if (tools is null) return 2;
        foreach (var (name, path) in new[] { ("ffmpeg", tools.Options.ExecutablePath), ("ffprobe", tools.Options.ProbeExecutablePath) })
        {
            var start = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-version");
            try
            {
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start media tool.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                    await Task.WhenAll(stdout, stderr);
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    Console.Error.WriteLine($"{name} timed out.");
                    return 2;
                }
                if (process.ExitCode != 0 || !(await stdout).StartsWith(name + " version", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine($"Unexpected {name} version response. Check the configured executable.");
                    return 2;
                }
                Console.WriteLine($"{name} OK ({path})");
            }
            catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
            {
                Console.Error.WriteLine($"Cannot start {name}. Check file permissions and CPU architecture.");
                return 2;
            }
        }
        return 0;
    }
}
