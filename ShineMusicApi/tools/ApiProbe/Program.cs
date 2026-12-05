using ShineMusic.Tools.ApiProbe;

if (args.Length == 0 || args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("Usage: ApiProbe smoke|upload-to-stream [--base http://127.0.0.1:5180]");
    Console.WriteLine("Credentials: SMOKE_ADMIN_USERNAME / SMOKE_ADMIN_PASSWORD; audio: SMOKE_TEST_AUDIO; base: SMOKE_BASE.");
    return args.Length == 0 ? 2 : 0;
}

var mode = args[0];
var baseUrl = Environment.GetEnvironmentVariable("SMOKE_BASE") ?? "http://127.0.0.1:5180";
for (var index = 1; index < args.Length; index++)
{
    if (args[index] != "--base" || index + 1 == args.Length)
    {
        Console.Error.WriteLine("Invalid arguments. Use --help for usage.");
        return 2;
    }
    baseUrl = args[++index];
}
if (mode is not ("smoke" or "upload-to-stream") || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin)
    || origin.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(origin.UserInfo)
    || !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment))
{
    Console.Error.WriteLine("Invalid command or base URL. Use --help for usage.");
    return 2;
}

using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
using var client = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan };
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
var audio = Environment.GetEnvironmentVariable("SMOKE_TEST_AUDIO");
if (string.IsNullOrEmpty(audio))
{
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
        var candidate = Path.Combine(directory.FullName, "logs", "e2e-smoke.flac");
        if (File.Exists(candidate)) { audio = candidate; break; }
    }
}
var runner = new ProbeRunner(client, Console.Out, new ProbeOptions(
    Environment.GetEnvironmentVariable("SMOKE_ADMIN_USERNAME"),
    Environment.GetEnvironmentVariable("SMOKE_ADMIN_PASSWORD"), audio));
try
{
    return mode == "smoke"
        ? await runner.RunSmokeAsync(cancellation.Token).ConfigureAwait(false)
        : await runner.RunUploadToStreamAsync(cancellation.Token).ConfigureAwait(false);
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Probe cancelled.");
    return 130;
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
{
    Console.Error.WriteLine($"Probe failed: {exception.GetType().Name}.");
    return 1;
}
