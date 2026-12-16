using ShineMusic.Model.Options;
using ShineMusic.MediaTools;

namespace ShineMusic.Service;

/// <summary>Resolve media commands without invoking a shell or changing the process PATH.</summary>
public sealed class MediaToolLocator
{
    private readonly MediaToolPathResolver _resolver;

    public MediaToolLocator(string contentRoot) : this(contentRoot, Environment.GetEnvironmentVariable("PATH")) { }

    internal MediaToolLocator(string contentRoot, string? searchPath)
    {
        _resolver = new MediaToolPathResolver(contentRoot, searchPath);
    }

    public static string? FindRepositoryRoot(string start) => MediaToolPathResolver.FindRepositoryRoot(start);

    public static bool CanExecute(string path) => MediaToolPathResolver.CanExecute(path);

    /// <summary>Keep explicit paths even when missing. Unresolved names retain the normal process-start error.</summary>
    public string Resolve(string configured) => _resolver.Resolve(configured);

    public void ConfigureFfmpeg(FfmpegOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ExecutablePath = Resolve(options.ExecutablePath);
        options.ProbeExecutablePath = Resolve(options.ProbeExecutablePath);
    }
}
