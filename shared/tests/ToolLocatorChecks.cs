namespace ShineMusic.MediaTools.Testing;

/// <summary>The same path and permission examples run against all three host adapters.</summary>
internal static class ToolLocatorChecks
{
    internal static void Run(Func<string, string, string?, string> resolve)
    {
        var root = Directory.CreateTempSubdirectory("shine-tool-conformance-").FullName;
        try
        {
            var contentRoot = Path.Combine(root, "ShineMusicApi", "Host");
            Directory.CreateDirectory(contentRoot);
            File.WriteAllText(Path.Combine(root, "ShineMusicApi", "ShineMusic.slnx"), "<Solution />");
            foreach (var name in new[] { "ffmpeg", "ffprobe", "yt-dlp" })
            {
                var first = Tool(Path.Combine(root, "中文 first"), name);
                var next = Tool(Path.Combine(root, "second"), name);
                var toolsDirectory = Path.Combine(root, "ShineMusicApi", "tools");
                var fallback = Tool(name == "yt-dlp" ? toolsDirectory : Path.Combine(toolsDirectory, "ffmpeg", "bin"), name);
                var path = string.Join(Path.PathSeparator, "relative", Path.GetDirectoryName(first), Path.GetDirectoryName(next));
                Equal(first, resolve(name, contentRoot, path));
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(first, UnixFileMode.UserRead);
                    Equal(next, resolve(name, contentRoot, path));
                    // For the owner, group/other execute bits do not grant execution
                    // when owner execute is absent. root is exempt from that rule.
                    if (Environment.UserName != "root")
                    {
                        File.SetUnixFileMode(first, UnixFileMode.UserRead | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                        Equal(next, resolve(name, contentRoot, path));
                    }
                }
                File.Delete(first);
                Equal(next, resolve(name, contentRoot, path));
                File.Delete(next);
                Equal(fallback, resolve(name, contentRoot, path));
                Equal(Path.Combine(contentRoot, "custom", name), resolve(Path.Combine("custom", name), contentRoot, path));
                Equal(first, resolve(first, contentRoot, path)); // explicit missing paths stay explicit
            }
            Equal("custom-command", resolve("custom-command", contentRoot, ""));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string Tool(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.WriteAllText(path, "fixture");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return path;
    }

    private static void Equal(string expected, string actual)
    {
        if (expected != actual) throw new InvalidOperationException($"Expected tool '{expected}', resolved '{actual}'.");
    }
}
