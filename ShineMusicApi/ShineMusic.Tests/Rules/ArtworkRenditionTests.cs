using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Repository.Data;
using ShineMusic.Service.Application;
using ShineMusic.Service.Media;
using ShineMusic.Tests.Acceptance;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class ArtworkRenditionTests
{
    [FfmpegTheory]
    [InlineData(800, 96, 96)]
    [InlineData(800, 320, 320)]
    [InlineData(800, 640, 640)]
    [InlineData(40, 640, 40)]
    public async Task Real_encoder_preserves_aspect_ratio_and_does_not_upscale(int width, int size, int expectedWidth)
    {
        using var f = new Fixture();
        var source = Path.Combine(f.Root, "source.ppm");
        var output = Path.Combine(f.Root, "result.jpg");
        var header = System.Text.Encoding.ASCII.GetBytes($"P6\n{width} {width / 2}\n255\n");
        await File.WriteAllBytesAsync(source, header.Concat(Enumerable.Repeat((byte)120, width * (width / 2) * 3)).ToArray());
        var options = TestFfmpeg.Options();
        var encoder = new FfmpegArtworkRenditionEncoder(Options.Create(options));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await encoder.EncodeAsync(source, output, size, deadline.Token);
        var start = new ProcessStartInfo(options.ProbeExecutablePath)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0:s=x", output })
            start.ArgumentList.Add(argument);
        using var probe = Process.Start(start)!;
        var dimensions = probe.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = probe.StandardError.ReadToEndAsync(deadline.Token);
        await probe.WaitForExitAsync(deadline.Token);
        Assert.True(probe.ExitCode == 0, await errors);
        Assert.Equal($"{expectedWidth}x{expectedWidth / 2}", (await dimensions).Trim());
    }

    [Fact]
    public async Task Original_and_unsupported_sizes_do_not_start_encoder()
    {
        using var f = new Fixture();
        foreach (int? size in new int?[] { null, 0, 97, 10000 })
            Assert.Same(f.Original, await f.Service.ResolveAsync(f.Original, size, default));
        Assert.Equal(0, f.Encoder.Calls);
    }

    [Fact]
    public async Task Sizes_are_cached_separately_and_source_changes_invalidate_them()
    {
        using var f = new Fixture();
        var first = await f.Service.ResolveAsync(f.Original, 96, default);
        Assert.NotEqual(f.Original.FilePath, first.FilePath);
        Assert.Equal("image/jpeg", first.ContentType);
        Assert.Equal(first, await f.Service.ResolveAsync(f.Original, 96, default));
        var grid = await f.Service.ResolveAsync(f.Original, 320, default);
        Assert.NotEqual(first.FilePath, grid.FilePath);
        var highDensity = await f.Service.ResolveAsync(f.Original, 640, default);
        Assert.NotEqual(grid.FilePath, highDensity.FilePath);
        Assert.Equal(highDensity, await f.Service.ResolveAsync(f.Original, 640, default));
        await File.WriteAllBytesAsync(f.Original.FilePath, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(f.Original.FilePath, DateTime.UtcNow.AddMinutes(1));
        var changed = await f.Service.ResolveAsync(f.Original, 96, default);
        Assert.NotEqual(first.FilePath, changed.FilePath);
        Assert.Equal(4, f.Encoder.Calls);
        Assert.Empty(Directory.GetFiles(f.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Concurrent_requests_share_generation_and_caller_cancellation_does_not_cancel_peers()
    {
        using var f = new Fixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Encoder.BeforeWrite = async token => { started.TrySetResult(); await release.Task.WaitAsync(token); };
        using var cancelled = new CancellationTokenSource();
        var first = f.Service.ResolveAsync(f.Original, 96, cancelled.Token);
        await started.Task;
        var peers = Enumerable.Range(0, 8).Select(_ => f.Service.ResolveAsync(f.Original, 96, default)).ToArray();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.TrySetResult();
        var results = await Task.WhenAll(peers);
        Assert.All(results, result => Assert.Equal(results[0], result));
        Assert.NotEqual(f.Original, results[0]);
        Assert.Equal(1, f.Encoder.Calls);
    }

    [Fact]
    public async Task Failure_falls_back_and_never_publishes_a_partial_file()
    {
        using var f = new Fixture();
        f.Encoder.Fail = true;
        Assert.Same(f.Original, await f.Service.ResolveAsync(f.Original, 96, default));
        Assert.Empty(Directory.GetFiles(Path.Combine(f.Root, "artwork-renditions"), "*", SearchOption.AllDirectories));
        f.Encoder.Fail = false;
        Assert.NotEqual(f.Original, await f.Service.ResolveAsync(f.Original, 96, default));
    }

    [Fact]
    public async Task Missing_ffmpeg_falls_back_without_database_or_process_dependencies()
    {
        using var f = new Fixture();
        var encoder = new FfmpegArtworkRenditionEncoder(Options.Create(new FfmpegOptions { ExecutablePath = Path.Combine(f.Root, "missing-ffmpeg") }));
        var service = new ArtworkRenditionService(f.Paths, encoder, NullLogger<ArtworkRenditionService>.Instance);
        Assert.Same(f.Original, await service.ResolveAsync(f.Original, 96, default));
    }

    [Fact]
    public async Task Generation_timeout_cancels_encoder_and_returns_original()
    {
        using var f = new Fixture();
        var observedCancellation = false;
        f.Encoder.BeforeWrite = async token =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { observedCancellation = true; throw; }
        };
        Assert.Same(f.Original, await f.Service.ResolveAsync(f.Original, 96, default));
        Assert.True(observedCancellation);
    }

    [Fact]
    public async Task Cached_rendition_still_requires_public_visibility_for_every_request()
    {
        using var f = new Fixture();
        var store = new VisibilityStore();
        var useCase = new ArtworkReadUseCase(store, f.Paths);
        var controller = new ArtworkController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var id = Guid.NewGuid();
        var visible = await controller.GetArtwork(useCase, f.Service, id, 96, default);
        var fileResult = Assert.IsType<PhysicalFileHttpResult>(visible);
        Assert.True(fileResult.EntityTag?.IsWeak);
        Assert.Equal("private, no-cache", controller.Response.Headers.CacheControl);
        store.Visible = false;
        var revoked = await controller.GetArtwork(useCase, f.Service, id, 96, default);
        Assert.IsNotType<PhysicalFileHttpResult>(revoked);
        Assert.Equal(2, store.Calls);
        Assert.Equal(1, f.Encoder.Calls);
    }

    private sealed class VisibilityStore : IArtworkVisibilityStore
    {
        public bool Visible = true;
        public int Calls;
        public Task<PublicArtworkAsset?> GetPublicAsync(Guid id, CancellationToken token)
        { Calls++; return Task.FromResult(Visible ? new PublicArtworkAsset("cover.png", "image/png") : null); }
    }

    private sealed class Encoder : IArtworkRenditionEncoder
    {
        public int Calls;
        public bool Fail;
        public Func<CancellationToken, Task>? BeforeWrite;
        public async Task EncodeAsync(string source, string destination, int size, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if (BeforeWrite is not null) await BeforeWrite(token);
            await File.WriteAllBytesAsync(destination, [0xff, 0xd8, 0xff, 0xd9], token);
            if (Fail) throw new IOException("Test encoder failure.");
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "shine-artwork-" + Guid.NewGuid().ToString("N"));
        public LibraryStoragePaths Paths { get; }
        public Encoder Encoder { get; } = new();
        public ArtworkRenditionService Service { get; }
        public ArtworkReadUseCase.Result Original { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Paths = new LibraryStoragePaths(Options.Create(new StorageOptions { LibraryRoot = Root }), new Environment(Root));
            Original = new(Path.Combine(Root, "cover.png"), "image/png");
            File.WriteAllBytes(Original.FilePath, [1, 2, 3]);
            Service = new(Paths, Encoder, NullLogger<ArtworkRenditionService>.Instance);
        }
        public void Dispose()
        {
            Service.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class Environment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "ShineMusic.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
