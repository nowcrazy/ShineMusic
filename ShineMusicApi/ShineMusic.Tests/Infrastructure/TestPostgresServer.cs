using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Npgsql;

namespace ShineMusic.Tests.Infrastructure;

/// <summary>Uses an explicit test database, or owns one temporary PostgreSQL container per test process.</summary>
internal static class TestPostgresServer
{
    private const string ConnectionVariable = "SHINEMUSIC_TEST_POSTGRES_CONNECTION";
    private static readonly Lazy<DockerPostgresServer> LocalServer = new(DockerPostgresServer.Start);

    internal static string GetConnectionString() => ResolveConnectionString(
        Environment.GetEnvironmentVariable(ConnectionVariable), () => LocalServer.Value.ConnectionString);

    internal static string ResolveConnectionString(string? configured, Func<string> fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        var connectionString = string.IsNullOrWhiteSpace(configured) ? fallback() : configured;
        NpgsqlConnectionStringBuilder connection;
        try { connection = new NpgsqlConnectionStringBuilder(connectionString); }
        catch (ArgumentException)
        {
            throw new InvalidOperationException(
                $"{ConnectionVariable} must be a valid PostgreSQL test connection string.");
        }
        if (string.IsNullOrWhiteSpace(connection.Database)
            || !connection.Database.StartsWith("shinemusic_test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{ConnectionVariable} must target a dedicated database whose name starts with shinemusic_test; development databases are not accepted.");
        return connection.ConnectionString;
    }

    internal static int ReadHostPort(string binding)
    {
        const string Prefix = "127.0.0.1:";
        if (!binding.Trim().StartsWith(Prefix, StringComparison.Ordinal)
            || !int.TryParse(binding.Trim().AsSpan(Prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
            throw new InvalidOperationException("Docker did not return a single localhost PostgreSQL port binding.");
        return port;
    }

    private static InvalidOperationException SetupError(string reason) => new(
        $"{reason} Database tests can start independently when Docker is running and the local postgres:16-alpine image is available (prepare it with docker pull postgres:16-alpine), or set {ConnectionVariable} to an existing dedicated shinemusic_test* PostgreSQL database. Test setup never downloads an image or uses the development database.");

    private sealed class DockerPostgresServer : IDisposable
    {
        private const string Image = "postgres:16-alpine";
        private const string OwnerLabel = "shinemusic.test-owner";
        private readonly string _docker;
        private readonly string _runId = Guid.NewGuid().ToString("N");
        private string? _containerId;
        private int _disposed;

        private DockerPostgresServer(string docker) => _docker = docker;

        private string ContainerName => "shinemusic-test-" + _runId;
        internal string ConnectionString { get; private set; } = "";

        internal static DockerPostgresServer Start()
        {
            var server = new DockerPostgresServer(FindDocker());
            // Register before creating the container so normal early process exits also clean it up.
            AppDomain.CurrentDomain.ProcessExit += server.OnProcessExit;
            try
            {
                server.StartContainer();
                return server;
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }

        private void StartContainer()
        {
            RequireSuccess(Run(["info", "--format", "{{.ServerVersion}}"]), "Docker is not available.");
            RequireSuccess(Run(["image", "inspect", "--format", "{{.Id}}", Image]),
                "The local postgres:16-alpine image is missing.");

            var database = "shinemusic_test_" + _runId;
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var environment = new Dictionary<string, string>
            {
                ["POSTGRES_USER"] = "shinemusic",
                ["POSTGRES_PASSWORD"] = password,
                ["POSTGRES_DB"] = database
            };
            // Names only in arguments; the password is passed in this child process's environment.
            var created = Run(["create", "--rm", "--pull=never", "--name", ContainerName,
                "--label", OwnerLabel + "=" + _runId, "--publish", "127.0.0.1::5432",
                "--env", "POSTGRES_USER", "--env", "POSTGRES_PASSWORD", "--env", "POSTGRES_DB", Image],
                environment, timeoutSeconds: 30);
            RequireSuccess(created, "Could not create an isolated PostgreSQL test container.");
            var id = created.Output.Trim();
            if (!IsContainerId(id)) throw SetupError("Docker did not return a valid test container ID.");
            _containerId = id;
            RequireSuccess(Run(["start", id], timeoutSeconds: 30), "Could not start the PostgreSQL test container.");
            var binding = Run(["port", id, "5432/tcp"]);
            RequireSuccess(binding, "Could not discover the PostgreSQL test container's random port.");
            var connection = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1", Port = ReadHostPort(binding.Output), Database = database,
                Username = "shinemusic", Password = password
            };
            ConnectionString = connection.ConnectionString;
            connection.Pooling = false;
            connection.Timeout = 1;
            connection.CommandTimeout = 1;
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(30))
            {
                try
                {
                    using var ready = new NpgsqlConnection(connection.ConnectionString);
                    ready.Open();
                    return;
                }
                catch (Exception error) when (error is NpgsqlException or TimeoutException)
                {
                    Thread.Sleep(100);
                }
            }
            throw SetupError("The isolated PostgreSQL test container did not become ready within 30 seconds.");
        }

        private static string FindDocker()
        {
            var executable = OperatingSystem.IsWindows() ? "docker.exe" : "docker";
            var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.Combine(path.Trim('"'), executable)).ToList();
            if (OperatingSystem.IsWindows())
            {
                foreach (var folder in new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                })
                {
                    if (string.IsNullOrWhiteSpace(folder)) continue;
                    candidates.Add(Path.Combine(folder, "Docker", "Docker", "resources", "bin", executable));
                    candidates.Add(Path.Combine(folder, "Programs", "DockerDesktop", "resources", "bin", executable));
                }
            }
            return candidates.FirstOrDefault(File.Exists) ?? throw SetupError("Docker CLI was not found.");
        }

        private (int ExitCode, string Output) Run(string[] arguments,
            Dictionary<string, string>? environment = null, int timeoutSeconds = 10)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(_docker)
                {
                    UseShellExecute = false, RedirectStandardOutput = true,
                    RedirectStandardError = true, CreateNoWindow = true
                }
            };
            foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
            if (environment is not null)
                foreach (var (name, value) in environment) process.StartInfo.Environment[name] = value;
            try
            {
                if (!process.Start()) throw SetupError("Docker CLI could not be started.");
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(timeoutSeconds * 1000))
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    throw SetupError($"Docker test setup or cleanup exceeded its {timeoutSeconds}-second timeout.");
                }
                if (!Task.WhenAll(stdout, stderr).Wait(TimeSpan.FromSeconds(5)))
                    throw SetupError("Docker CLI did not finish returning its output.");
                return (process.ExitCode, stdout.GetAwaiter().GetResult());
            }
            catch (Exception error) when (error is Win32Exception or IOException)
            {
                throw SetupError("Docker CLI could not be executed.");
            }
        }

        private static void RequireSuccess((int ExitCode, string Output) result, string message)
        {
            if (result.ExitCode != 0) throw SetupError(message);
        }

        private static bool IsContainerId(string id) => id.Length == 64
            && id.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

        private void OnProcessExit(object? sender, EventArgs args) => Dispose();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            try
            {
                // A create timeout can leave a container even if no ID reached this process.
                // Resolve the random name, verify ownership, and only ever remove the full ID.
                var inspected = Run(["container", "inspect", "--format",
                    "{{.Id}}|{{index .Config.Labels \"" + OwnerLabel + "\"}}", _containerId ?? ContainerName]);
                if (inspected.ExitCode != 0) return;
                var identity = inspected.Output.Trim().Split('|');
                if (identity.Length != 2 || !IsContainerId(identity[0]) || identity[1] != _runId
                    || (_containerId is not null && identity[0] != _containerId))
                    throw new InvalidOperationException("The test container ownership check did not match.");
                RequireSuccess(Run(["container", "rm", "--force", identity[0]]),
                    "Could not remove this process's isolated PostgreSQL test container.");
            }
            catch (Exception)
            {
                // ProcessExit cannot propagate cleanup failures; identify only this run's resource.
                Console.Error.WriteLine($"Could not clean up isolated PostgreSQL test container {ContainerName}. Check Docker and remove that container if it still exists.");
            }
        }
    }
}
