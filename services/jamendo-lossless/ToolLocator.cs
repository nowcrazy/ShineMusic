using ShineMusic.MediaTools;

namespace JamendoLossless;

internal static class ToolLocator
{
    internal static string Resolve(string configured, string contentRoot, string? searchPath) =>
        new MediaToolPathResolver(contentRoot, searchPath).Resolve(configured);

    internal static string Resolve(string configured, string contentRoot) =>
        Resolve(configured, contentRoot, Environment.GetEnvironmentVariable("PATH"));
}
