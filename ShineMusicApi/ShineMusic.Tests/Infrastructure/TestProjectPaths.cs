using System.Runtime.CompilerServices;

namespace ShineMusic.Tests.Infrastructure;

/// <summary>Locates checked-in API configuration independently of the test output layout.</summary>
internal static class TestProjectPaths
{
    internal static string ApiDirectory([CallerFilePath] string sourceFilePath = "") =>
        FindApiDirectory(AppContext.BaseDirectory, Directory.GetCurrentDirectory(), Path.GetDirectoryName(sourceFilePath));

    internal static string FindApiDirectory(params string?[] startDirectories)
    {
        foreach (var start in startDirectories)
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
            {
                foreach (var candidate in new[]
                {
                    directory.FullName,
                    Path.Combine(directory.FullName, "ShineMusic.Api"),
                    Path.Combine(directory.FullName, "ShineMusicApi", "ShineMusic.Api")
                })
                {
                    // Output directories can contain copied configuration; require the source project too.
                    if (File.Exists(Path.Combine(candidate, "ShineMusic.Api.csproj"))
                        && File.Exists(Path.Combine(candidate, "appsettings.json")))
                        return candidate;
                }
            }
        }
        throw new DirectoryNotFoundException("Could not locate the repository ShineMusic.Api project and appsettings.");
    }
}
