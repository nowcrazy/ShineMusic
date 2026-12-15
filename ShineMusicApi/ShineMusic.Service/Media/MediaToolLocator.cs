using ShineMusic.Model.Options;

namespace ShineMusic.Service;

/// <summary>Resolve media commands without invoking a shell or changing the process PATH.</summary>
public sealed class MediaToolLocator
{
    private readonly string _contentRoot;
    private readonly string[] _directories;

    public MediaToolLocator(string contentRoot) : this(contentRoot, Environment.GetEnvironmentVariable("PATH")) { }

    internal MediaToolLocator(string contentRoot, string? searchPath)
    {
        _contentRoot = Path.GetFullPath(contentRoot);
        _directories = (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
    }

    public static string? FindRepositoryRoot(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "ShineMusicApi", "ShineMusic.slnx")))
                return directory.FullName;
        return null;
    }

    public static bool CanExecute(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        try
        {
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & execute) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Keep explicit paths even when missing. Unresolved names retain the normal process-start error.</summary>
    public string Resolve(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return string.Empty;
        if (Path.IsPathRooted(configured) || Path.GetFileName(configured) != configured)
            return Path.GetFullPath(configured, _contentRoot);

        var name = OperatingSystem.IsWindows() && !Path.HasExtension(configured) ? configured + ".exe" : configured;
        foreach (var directory in _directories)
        {
            var candidate = Path.Combine(directory, name);
            if (CanExecute(candidate)) return candidate;
        }

        // Only the standard names have a repository fallback. Never substitute a different tool for a custom name.
        if (configured is "yt-dlp" or "ffmpeg" or "ffprobe" && FindRepositoryRoot(_contentRoot) is { } root)
        {
            var tools = Path.Combine(root, "ShineMusicApi", "tools");
            var candidate = configured == "yt-dlp" ? Path.Combine(tools, name) : Path.Combine(tools, "ffmpeg", "bin", name);
            if (CanExecute(candidate)) return candidate;
        }
        return configured;
    }

    public void ConfigureFfmpeg(FfmpegOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ExecutablePath = Resolve(options.ExecutablePath);
        options.ProbeExecutablePath = Resolve(options.ProbeExecutablePath);
    }
}
