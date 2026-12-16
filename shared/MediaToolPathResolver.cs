using System.Runtime.InteropServices;
using System.Text;

namespace ShineMusic.MediaTools;

/// <summary>Shared by the API, Archive and Jamendo without loading another host's dependencies.</summary>
internal sealed class MediaToolPathResolver
{
    private readonly string contentRoot;
    private readonly string[] directories;

    internal MediaToolPathResolver(string contentRoot, string? searchPath)
    {
        this.contentRoot = Path.GetFullPath(contentRoot);
        directories = (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
    }

    internal static string? FindRepositoryRoot(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "ShineMusicApi", "ShineMusic.slnx")))
                return directory.FullName;
        return null;
    }

    internal static bool CanExecute(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        // faccessat with AT_EACCESS checks this process's effective identity, ACLs
        // and directory traversal. An execute bit belonging to another user is
        // insufficient. The constants are defined by each platform's fcntl.h.
        var currentDirectory = OperatingSystem.IsMacOS() ? -2 : -100;
        var effectiveAccess = OperatingSystem.IsMacOS() ? 0x0010 : 0x0200;
        var nativePath = Encoding.UTF8.GetBytes(path + '\0');
        try { return FAccessAt(currentDirectory, nativePath, 1 /* X_OK */, effectiveAccess) == 0; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "faccessat", ExactSpelling = true, SetLastError = true)]
    private static extern int FAccessAt(int directory, [In] byte[] path, int mode, int flags);

    /// <summary>Explicit paths stay explicit; unqualified commands try usable PATH entries before repository tools.</summary>
    internal string Resolve(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return string.Empty;
        if (Path.IsPathRooted(configured) || Path.GetFileName(configured) != configured)
            return Path.GetFullPath(configured, contentRoot);

        var name = OperatingSystem.IsWindows() && !Path.HasExtension(configured) ? configured + ".exe" : configured;
        foreach (var directory in directories)
        {
            var candidate = Path.Combine(directory, name);
            if (CanExecute(candidate)) return candidate;
        }
        if (configured is "yt-dlp" or "ffmpeg" or "ffprobe" && FindRepositoryRoot(contentRoot) is { } root)
        {
            var tools = Path.Combine(root, "ShineMusicApi", "tools");
            var candidate = configured == "yt-dlp" ? Path.Combine(tools, name) : Path.Combine(tools, "ffmpeg", "bin", name);
            if (CanExecute(candidate)) return candidate;
        }
        return configured;
    }
}
