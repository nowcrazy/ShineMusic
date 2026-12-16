using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Service.Media;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class TemporaryPlaybackCacheBudgetTests
{
    [Fact]
    public async Task Repeated_range_leases_do_not_rescan_a_thousand_cached_files()
    {
        using var files = new Fixture(maxCacheBytes: 1_000_000);
        Directory.CreateDirectory(files.CacheRoot);
        for (var index = 0; index < 1_000; index++)
            await File.WriteAllBytesAsync(Path.Combine(files.CacheRoot, index.ToString("x64", System.Globalization.CultureInfo.InvariantCulture) + ".m4a"), [1]);
        using var service = files.Service();
        await service.InitializeAsync();
        var scans = service.CacheDirectoryScanCount;
        var track = Guid.NewGuid();

        for (var request = 0; request < 100; request++)
        {
            await using var lease = await service.GetAacAsync(track, files.Source, "same-source", default);
            Assert.Equal(256, lease.Length);
        }

        Assert.Equal(scans, service.CacheDirectoryScanCount);
        Assert.Equal(1, files.Transcoder.Calls);
        Assert.Equal(1_001, Directory.EnumerateFiles(files.CacheRoot, "*.m4a").Count());
    }

    [Fact]
    public async Task A_new_rendition_evicts_an_idle_file_using_incremental_size_accounting()
    {
        using var files = new Fixture(maxCacheBytes: 300);
        using var service = files.Service();
        await using (var first = await service.GetAacAsync(Guid.NewGuid(), files.Source, "first", default)) { }
        var oldPath = Assert.Single(Directory.EnumerateFiles(files.CacheRoot, "*.m4a"));
        var scans = service.CacheDirectoryScanCount;

        await using var second = await service.GetAacAsync(Guid.NewGuid(), files.Source, "second", default);

        Assert.False(File.Exists(oldPath));
        Assert.Single(Directory.EnumerateFiles(files.CacheRoot, "*.m4a"));
        Assert.Equal(256, second.Length);
        Assert.Equal(scans, service.CacheDirectoryScanCount);
    }

    [Fact]
    public async Task Periodic_reconciliation_accounts_for_external_files_without_evicting_an_active_lease()
    {
        using var files = new Fixture(maxCacheBytes: 300);
        using var service = files.Service();
        await using var active = await service.GetAacAsync(Guid.NewGuid(), files.Source, "active", default);
        var untracked = Path.Combine(files.CacheRoot, new string('f', 64) + ".m4a");
        await File.WriteAllBytesAsync(untracked, new byte[128]);
        var scans = service.CacheDirectoryScanCount;

        await service.CleanupAsync();

        Assert.Equal(scans + 1, service.CacheDirectoryScanCount);
        Assert.False(File.Exists(untracked));
        Assert.True(active.Content.CanRead);
        Assert.Equal(0xA4, active.Content.ReadByte());
        Assert.Single(Directory.EnumerateFiles(files.CacheRoot, "*.m4a"));
    }

    [Fact]
    public async Task Reconciliation_during_conversion_does_not_remove_the_pending_rendition()
    {
        using var files = new Fixture();
        files.Transcoder.WaitForRelease = true;
        using var service = files.Service();
        var acquiring = service.GetAacAsync(Guid.NewGuid(), files.Source, "pending", default);
        await files.Transcoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await service.CleanupAsync();
        files.Transcoder.Release.TrySetResult();
        await using var lease = await acquiring;
        await service.CleanupAsync();

        Assert.Equal(256, lease.Length);
        Assert.Equal(0xA4, lease.Content.ReadByte());
        Assert.Single(Directory.EnumerateFiles(files.CacheRoot, "*.m4a"));
    }

    private sealed class Fixture(long maxCacheBytes = 4_096) : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "shine-cache-budget-" + Guid.NewGuid().ToString("N"));
        public string CacheRoot => Path.Combine(_root, "cache");
        public Transcoder Transcoder { get; } = new();
        public string Source
        {
            get
            {
                Directory.CreateDirectory(_root);
                var path = Path.Combine(_root, "original.flac");
                if (!File.Exists(path)) File.WriteAllBytes(path, new byte[128]);
                return path;
            }
        }
        public TemporaryPlaybackService Service() => new(
            Options.Create(new TemporaryPlaybackOptions { CacheDirectory = CacheRoot, MaxEntryBytes = 256, MaxCacheBytes = maxCacheBytes }),
            Options.Create(new StorageOptions { LibraryRoot = Path.Combine(_root, "library"), QuarantineRoot = Path.Combine(_root, "quarantine") }),
            Transcoder, new Environment { ContentRootPath = _root }, NullLogger<TemporaryPlaybackService>.Instance);
        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class Transcoder : IMediaTranscoder
    {
        public int Calls { get; private set; }
        public bool WaitForRelease { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task TranscodeToAacAsync(string sourcePath, string destinationPath, int bitrateKbps, CancellationToken cancellationToken)
        {
            Calls++;
            Started.TrySetResult();
            if (WaitForRelease) await Release.Task.WaitAsync(cancellationToken);
            await File.WriteAllBytesAsync(destinationPath, Enumerable.Repeat((byte)0xA4, 256).ToArray(), cancellationToken);
        }
        public Task<MediaProbe> ProbeAsync(string sourcePath, CancellationToken cancellationToken) =>
            Task.FromResult(new MediaProbe("m4a", "aac", 192, 1_000, "mov,mp4,m4a", 44_100, null, 2, "LC"));
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "ShineMusic.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
