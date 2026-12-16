using System.Diagnostics;
using System.Reflection;
using ArchiveLossless;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

if (args is ["--hold-file", var heldPath, var readyPath])
{
    await using var held = new FileStream(heldPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    await File.WriteAllTextAsync(readyPath + ".tmp", Environment.ProcessId.ToString());
    File.Move(readyPath + ".tmp", readyPath);
    await Task.Delay(Timeout.Infinite);
    return 0;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("simulated upstream download, truncation rejection and HTTP Range", ArchiveHttpRegressionChecks.RunAsync),
    ("all host tool paths follow shared permission and candidate rules", () =>
    {
        ShineMusic.MediaTools.Testing.ToolLocatorChecks.Run(ToolLocator.Resolve);
        return Task.CompletedTask;
    }),
    ("two cleanup failures do not block the next download", CleanupFailureKeepsSlotsAsync),
    ("partial cleanup failure still removes the unpublished file and manifest", () => CleanupTriesRemainingFilesAsync(failPartial: true)),
    ("destination cleanup failure still removes the manifest", () => CleanupTriesRemainingFilesAsync(failPartial: false)),
    ("published downloads retain their file and manifest", PublishedFilesSurviveCleanupAsync),
    ("ordinary business failures return exactly one slot", BusinessFailureKeepsSlotsAsync),
    ("cancellation before acquisition does not return a slot", PreCancelledWaitKeepsSlotsAsync),
    ("cancellation while waiting does not return an unacquired slot", QueuedCancellationKeepsSlotsAsync),
    ("cancelling a media process waits for its file handle to close", ProcessCancellationClosesFileAsync),
};
var failures = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception error)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {error}");
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static async Task CleanupFailureKeepsSlotsAsync()
{
    using var data = new TemporaryDirectory();
    using var service = CreateService(data.Path);
    Directory.Delete(data.Path);
    await File.WriteAllTextAsync(data.Path, "A file now blocks the configured data directory.");
    for (var attempt = 0; attempt < 2; attempt++)
        await ThrowsAsync<IOException>(() => service.DownloadAsync(InvalidRequest(), CancellationToken.None));
    File.Delete(data.Path);
    Directory.CreateDirectory(data.Path);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    await ThrowsAsync<ArgumentException>(() => service.DownloadAsync(InvalidRequest(), timeout.Token));
    Equal(2, Slots(service).CurrentCount, "cleanup failures leaked or duplicated download slots");
}

static async Task BusinessFailureKeepsSlotsAsync()
{
    using var data = new TemporaryDirectory();
    using var service = CreateService(data.Path);
    for (var attempt = 0; attempt < 5; attempt++)
    {
        await ThrowsAsync<ArgumentException>(() => service.DownloadAsync(InvalidRequest(), CancellationToken.None));
        Equal(2, Slots(service).CurrentCount, "one failed operation must return exactly one slot");
    }
}

static async Task CleanupTriesRemainingFilesAsync(bool failPartial)
{
    using var data = new TemporaryDirectory();
    var partial = System.IO.Path.Combine(data.Path, "download.part");
    var destination = System.IO.Path.Combine(data.Path, "download.flac");
    var manifest = System.IO.Path.Combine(data.Path, "download.json");
    var blocked = failPartial ? partial : destination;
    Directory.CreateDirectory(blocked);
    var removable = failPartial ? destination : partial;
    await File.WriteAllTextAsync(removable, "unpublished");
    await File.WriteAllTextAsync(manifest, "unpublished");
    try
    {
        CleanupFiles(partial, destination, manifest, published: false);
        throw new InvalidOperationException("deleting a directory as a file should fail");
    }
    catch (TargetInvocationException error) when (error.InnerException is IOException or UnauthorizedAccessException) { }
    if (File.Exists(removable) || File.Exists(manifest))
        throw new InvalidOperationException("one cleanup failure prevented the remaining file cleanup");
    if (!Directory.Exists(blocked)) throw new InvalidOperationException("cleanup removed the blocked directory");
}

static async Task PublishedFilesSurviveCleanupAsync()
{
    using var data = new TemporaryDirectory();
    var partial = System.IO.Path.Combine(data.Path, "download.part");
    var destination = System.IO.Path.Combine(data.Path, "download.flac");
    var manifest = System.IO.Path.Combine(data.Path, "download.json");
    await File.WriteAllTextAsync(partial, "temporary");
    await File.WriteAllTextAsync(destination, "verified download");
    await File.WriteAllTextAsync(manifest, "published");
    CleanupFiles(partial, destination, manifest, published: true);
    if (File.Exists(partial) || !File.Exists(destination) || !File.Exists(manifest))
        throw new InvalidOperationException("published file cleanup changed the wrong files");
}

static void CleanupFiles(string partial, string destination, string manifest, bool published)
{
    var method = typeof(ArchiveDownloadService).GetMethod("CleanupFiles", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("CleanupFiles not found");
    method.Invoke(null, [partial, destination, manifest, published]);
}

static async Task PreCancelledWaitKeepsSlotsAsync()
{
    using var data = new TemporaryDirectory();
    using var service = CreateService(data.Path);
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    await ThrowsAsync<OperationCanceledException>(() => service.DownloadAsync(InvalidRequest(), cancellation.Token));
    Equal(2, Slots(service).CurrentCount, "a pre-cancelled operation must not release a slot");
}

static async Task QueuedCancellationKeepsSlotsAsync()
{
    using var data = new TemporaryDirectory();
    using var service = CreateService(data.Path);
    var slots = Slots(service);
    await slots.WaitAsync();
    await slots.WaitAsync();
    try
    {
        using var cancellation = new CancellationTokenSource();
        var queued = service.DownloadAsync(InvalidRequest(), cancellation.Token);
        if (queued.IsCompleted) throw new InvalidOperationException("the third operation should wait for a slot");
        cancellation.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => queued);
        Equal(0, slots.CurrentCount, "cancellation while queued must not release an unacquired slot");
    }
    finally
    {
        slots.Release(2);
    }
    Equal(2, slots.CurrentCount, "the original holders should own both slots");
}

static async Task ProcessCancellationClosesFileAsync()
{
    using var data = new TemporaryDirectory();
    var heldPath = System.IO.Path.Combine(data.Path, "held.part");
    var readyPath = System.IO.Path.Combine(data.Path, "ready.txt");
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("missing process path");
    var childArguments = new List<string>();
    if (System.IO.Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        childArguments.Add(Assembly.GetExecutingAssembly().Location);
    childArguments.AddRange(["--hold-file", heldPath, readyPath]);
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var method = typeof(ArchiveDownloadService).GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("RunAsync not found");
    var running = (Task<string>)method.Invoke(null, [executable, childArguments.ToArray(), cancellation.Token])!;
    Process? child = null;
    try
    {
        var readyDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!File.Exists(readyPath) && !running.IsCompleted && DateTime.UtcNow < readyDeadline)
            await Task.Delay(20);
        if (!File.Exists(readyPath)) throw new InvalidOperationException("test child did not open its file");
        child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(readyPath)));
        cancellation.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => running);
        if (!child.HasExited) throw new InvalidOperationException("RunAsync returned before its child exited");
        using (new FileStream(heldPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        File.Delete(heldPath);
    }
    finally
    {
        cancellation.Cancel();
        try { await running; } catch (OperationCanceledException) { }
        if (child is not null)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            child.Dispose();
        }
    }
}

static ArchiveDownloadService CreateService(string dataPath) => new(
    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Archive:DataDirectory"] = dataPath }).Build(),
    new TestEnvironment { ContentRootPath = dataPath });

static DownloadRequest InvalidRequest() => new("invalid/identifier", "recording.flac");

static SemaphoreSlim Slots(ArchiveDownloadService service) =>
    (SemaphoreSlim)(typeof(ArchiveDownloadService).GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(service)
        ?? throw new InvalidOperationException("download semaphore not found"));

static async Task ThrowsAsync<TException>(Func<Task> action) where TException : Exception
{
    try { await action(); }
    catch (TException) { return; }
    throw new InvalidOperationException($"expected {typeof(TException).Name}");
}

static void Equal(int expected, int actual, string message)
{
    if (expected != actual) throw new InvalidOperationException($"{message}: expected {expected}, actual {actual}");
}

sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "archive-regression-" + Guid.NewGuid().ToString("N"));
    public TemporaryDirectory() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
        if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        else if (File.Exists(Path)) File.Delete(Path);
    }
}

sealed class TestEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = Environments.Development;
    public string ApplicationName { get; set; } = "ArchiveLossless.RegressionTests";
    public string ContentRootPath { get; set; } = "";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
