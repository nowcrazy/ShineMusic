using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class MediaToolLocatorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shine-tools-");
    private string ContentRoot => Path.Combine(_root.FullName, "ShineMusicApi", "ShineMusic.Api");

    [Theory]
    [InlineData("ffmpeg")]
    [InlineData("ffprobe")]
    [InlineData("yt-dlp")]
    public void Native_tool_on_path_precedes_repository_copy_and_uses_first_match(string name)
    {
        var fallback = RepositoryTool(name);
        var first = Tool("中文 目录", name);
        var second = Tool("more", name);
        var path = string.Join(Path.PathSeparator, "", "relative", Path.GetDirectoryName(first), Path.GetDirectoryName(second));
        var locator = new MediaToolLocator(ContentRoot, path);
        Assert.Equal(first, locator.Resolve(name));
        File.Delete(first);
        Assert.Equal(second, locator.Resolve(name));
        File.Delete(second);
        Assert.Equal(fallback, locator.Resolve(name));
        Assert.Equal(_root.FullName, MediaToolLocator.FindRepositoryRoot(ContentRoot));
    }

    [Fact]
    public void Explicit_paths_do_not_silently_select_a_different_program()
    {
        var installed = RepositoryTool("ffmpeg");
        var locator = new MediaToolLocator(ContentRoot, Path.GetDirectoryName(installed));
        var relative = Path.Combine("custom folder", "ffmpeg");
        Assert.Equal(Path.Combine(ContentRoot, relative), locator.Resolve(relative));
        Assert.Equal(installed, locator.Resolve(installed));
        Assert.Equal("custom-command", locator.Resolve("custom-command"));
        Assert.False(MediaToolLocator.CanExecute(locator.Resolve(relative)));
        Assert.False(MediaToolLocator.CanExecute(locator.Resolve("")));
    }

    [Fact]
    public void No_marker_or_native_tool_does_not_select_local_windows_files_on_unix()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "AGENTS.md"), "ignored");
        var windowsFile = Path.Combine(_root.FullName, "yt-dlp.exe");
        File.WriteAllText(windowsFile, "fixture");
        var locator = new MediaToolLocator(ContentRoot, _root.FullName);
        Assert.Null(MediaToolLocator.FindRepositoryRoot(ContentRoot));
        Assert.Equal(OperatingSystem.IsWindows() ? windowsFile : "yt-dlp", locator.Resolve("yt-dlp"));
    }

    [Fact]
    public void Unix_skips_a_file_without_execute_bits()
    {
        if (OperatingSystem.IsWindows()) return;
        var first = Tool("not executable", "ffprobe");
        File.SetUnixFileMode(first, UnixFileMode.UserRead);
        var second = Tool("working", "ffprobe");
        var path = Path.GetDirectoryName(first) + Path.PathSeparator + Path.GetDirectoryName(second);
        Assert.Equal(second, new MediaToolLocator(ContentRoot, path).Resolve("ffprobe"));
        Assert.False(MediaToolLocator.CanExecute(first));
    }

    [Fact]
    public void Unix_skips_group_or_other_execute_bits_when_the_owner_cannot_execute()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        var first = Tool("owner cannot execute", "ffprobe");
        File.SetUnixFileMode(first, UnixFileMode.UserRead | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        var second = Tool("owner can execute", "ffprobe");
        var path = Path.GetDirectoryName(first) + Path.PathSeparator + Path.GetDirectoryName(second);
        Assert.False(MediaToolLocator.CanExecute(first));
        Assert.Equal(second, new MediaToolLocator(ContentRoot, path).Resolve("ffprobe"));
    }

    [Fact]
    public void Application_options_use_the_content_root_for_both_relative_paths()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ffmpeg:ExecutablePath"] = "custom/ffmpeg",
            ["Ffmpeg:ProbeExecutablePath"] = "custom/ffprobe",
            ["Ffmpeg:TimeoutMinutes"] = "9"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddShineMusicOptions(config, new TestEnvironment(ContentRoot));
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<FfmpegOptions>>().Value;
        Assert.Equal(Path.Combine(ContentRoot, "custom", "ffmpeg"), options.ExecutablePath);
        Assert.Equal(Path.Combine(ContentRoot, "custom", "ffprobe"), options.ProbeExecutablePath);
        Assert.Equal(9, options.TimeoutMinutes);
    }

    [Fact]
    public async Task Playlist_tool_is_optional_and_missing_explicit_path_has_actionable_error()
    {
        var options = new SourceDownloadOptions();
        Assert.Equal("yt-dlp", options.YtDlp.ExecutablePath);
        options.YtDlp.ExecutablePath = "missing/yt-dlp";
        using var bridge = new YtDlpBridge(Options.Create(options), new TestEnvironment(ContentRoot), NullLogger<YtDlpBridge>.Instance);
        Assert.False(bridge.BinaryPresent);
        Assert.Equal(Path.Combine(ContentRoot, "missing", "yt-dlp"), bridge.ResolvedExecutablePath);
        var error = await Assert.ThrowsAsync<SourceUnavailableException>(() => bridge.EnsureAvailableAsync(default));
        Assert.Contains("SourceDownload__YtDlp__ExecutablePath", error.Message, StringComparison.Ordinal);
    }

    private string RepositoryTool(string name)
    {
        Directory.CreateDirectory(ContentRoot);
        File.WriteAllText(Path.Combine(_root.FullName, "ShineMusicApi", "ShineMusic.slnx"), "<Solution />");
        return Tool(name == "yt-dlp" ? "ShineMusicApi/tools" : "ShineMusicApi/tools/ffmpeg/bin", name);
    }

    private string Tool(string folder, string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root.FullName, folder));
        var path = Path.Combine(dir.FullName, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.WriteAllText(path, "fixture");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return path;
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "ShineMusic.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
