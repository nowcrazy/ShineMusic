using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Extensions;
using ShineMusic.Common.Logging;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class LoggingConfigurationTests
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void Console_filters_keep_startup_information_and_warnings_without_routine_noise(string environmentName)
    {
        using var configuration = LoadApiConfiguration(environmentName);
        using var console = new CapturingConsoleProvider();
        using var factory = LoggerFactory.Create(builder => builder
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddProvider(console));
        string[] startupCategories =
        [
            "Startup", "Startup.Database", "Worker.Startup", "Worker.Startup.Media",
            "Microsoft.Hosting.Lifetime"
        ];
        string[] routineCategories =
        [
            "Operations", "Operations.Request", "Auth", "Auth.Login",
            "ShineMusic.Service.Library", "Debug.Request", "DataExecution",
            "Microsoft.AspNetCore.Hosting.Diagnostics"
        ];
        var expected = new List<LogEntry>();

        foreach (var category in startupCategories)
        {
            var logger = factory.CreateLogger(category);
            Assert.True(logger.IsEnabled(LogLevel.Information), category);
            logger.LogInformation("startup information");
            expected.Add(new LogEntry(category, LogLevel.Information, "startup information"));
        }

        foreach (var category in routineCategories)
        {
            var logger = factory.CreateLogger(category);
            Assert.False(logger.IsEnabled(LogLevel.Information), category);
            logger.LogInformation("suppressed routine information");
        }

        foreach (var category in startupCategories.Concat(routineCategories))
        {
            var logger = factory.CreateLogger(category);
            Assert.False(logger.IsEnabled(LogLevel.Debug), category);
            logger.LogDebug("suppressed debug detail");
            Assert.True(logger.IsEnabled(LogLevel.Warning), category);
            logger.LogWarning("visible warning");
            expected.Add(new LogEntry(category, LogLevel.Warning, "visible warning"));
            Assert.True(logger.IsEnabled(LogLevel.Error), category);
            logger.LogError("visible error");
            expected.Add(new LogEntry(category, LogLevel.Error, "visible error"));
        }

        Assert.Equal(expected.ToArray(), console.Entries.ToArray());
    }

    [Theory]
    [InlineData("Development", false)]
    [InlineData("Development", true)]
    [InlineData("Production", false)]
    [InlineData("Production", true)]
    public void File_logs_keep_existing_categories_and_sql_debug_requires_file_only_opt_in(
        string environmentName, bool enableSqlDebug)
    {
        using var configuration = LoadApiConfiguration(environmentName, enableSqlDebug
            ? new Dictionary<string, string?> { ["Logging:File:LogLevel:DataExecution"] = "Debug" }
            : null);
        using var console = new CapturingConsoleProvider();
        var root = Path.Combine(Path.GetTempPath(), "ShineMusic-logging-config-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Dispose the real provider and its writers before reading or deleting temporary files.
            using (var factory = LoggerFactory.Create(builder => builder
                .AddConfiguration(configuration.GetSection("Logging"))
                .AddProvider(console)
                .AddFileLogger(options => { options.LogsRoot = root; options.MaxRetentionDays = 0; })))
            {
                factory.CreateLogger("Operations.Request").LogInformation("operation-information-probe");
                factory.CreateLogger("Auth.Login").LogInformation("auth-information-probe");
                factory.CreateLogger("Debug.Request").LogDebug("request-debug-probe");
                var sql = factory.CreateLogger("DataExecution");
                Assert.Equal(enableSqlDebug, sql.IsEnabled(LogLevel.Debug));
                sql.LogDebug("sql-debug-probe");
                sql.LogWarning("sql-warning-probe");
                var business = factory.CreateLogger("ShineMusic.Service.Library");
                Assert.Equal(environmentName == "Development", business.IsEnabled(LogLevel.Information));
                business.LogInformation("business-information-probe");
                business.LogWarning("business-warning-probe");
                business.LogError("business-error-probe");
            }

            Assert.Contains("operation-information-probe", ReadLogs(root, "operations"));
            Assert.Contains("auth-information-probe", ReadLogs(root, "auth"));
            Assert.Contains("request-debug-probe", ReadLogs(root, "debug"));
            var data = ReadLogs(root, "data");
            Assert.Equal(enableSqlDebug, data.Contains("sql-debug-probe", StringComparison.Ordinal));
            Assert.Contains("sql-warning-probe", data);
            var app = ReadLogs(root, "app");
            Assert.Equal(environmentName == "Development",
                app.Contains("business-information-probe", StringComparison.Ordinal));
            Assert.Contains("business-warning-probe", app);
            Assert.Contains("business-error-probe", app);
            Assert.Contains("business-error-probe", ReadLogs(root, "errors"));
            Assert.Equal(new[]
            {
                new LogEntry("DataExecution", LogLevel.Warning, "sql-warning-probe"),
                new LogEntry("ShineMusic.Service.Library", LogLevel.Warning, "business-warning-probe"),
                new LogEntry("ShineMusic.Service.Library", LogLevel.Error, "business-error-probe")
            }, console.Entries.ToArray());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void AddConsole_binds_the_simple_single_line_formatter_from_appsettings(string environmentName)
    {
        using var configuration = LoadApiConfiguration(environmentName);
        var services = new ServiceCollection();
        services.AddLogging(builder => builder
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddConsole());
        using var provider = services.BuildServiceProvider();

        var console = provider.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue;
        var formatter = provider.GetRequiredService<IOptionsMonitor<SimpleConsoleFormatterOptions>>().CurrentValue;

        Assert.Equal(ConsoleFormatterNames.Simple, console.FormatterName);
        Assert.True(formatter.SingleLine);
        Assert.Equal("HH:mm:ss ", formatter.TimestampFormat);
        Assert.False(formatter.IncludeScopes);
    }

    [Fact]
    public void Launch_profiles_do_not_disable_console_categories_with_None()
    {
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(FindApiDirectory(), "Properties", "launchSettings.json"),
                optional: false, reloadOnChange: false)
            .Build();
        var profiles = configuration.GetSection("profiles").GetChildren().ToArray();
        Assert.NotEmpty(profiles);

        foreach (var profile in profiles)
        {
            foreach (var variable in profile.GetSection("environmentVariables").GetChildren())
            {
                var key = variable.Key.Replace("__", ":", StringComparison.Ordinal);
                Assert.False(key.StartsWith("Logging:Console:LogLevel:", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(variable.Value, "None", StringComparison.OrdinalIgnoreCase),
                    $"Launch profile '{profile.Key}' disables console logging through '{variable.Key}'.");
            }
        }
    }

    [Theory]
    [InlineData("Development", null, 2000)]
    [InlineData("Production", null, 2000)]
    [InlineData("Development", "3500", 3500)]
    [InlineData("Production", "3500", 3500)]
    public void Cross_cutting_registration_binds_and_validates_request_options(
        string environmentName, string? threshold, int expected)
    {
        using var configuration = LoadApiConfiguration(environmentName, threshold is null
            ? null
            : new Dictionary<string, string?> { ["Logging:Requests:SlowRequestThresholdMs"] = threshold });
        var services = new ServiceCollection();
        services.AddShineMusicCrossCutting(configuration);
        using var provider = services.BuildServiceProvider();

        // Exercise production options registration without starting a host or resolving infrastructure services.
        provider.GetRequiredService<IStartupValidator>().Validate();
        var options = provider.GetRequiredService<IOptions<RequestLoggingOptions>>().Value;

        Assert.Equal("Logging:Requests", RequestLoggingOptions.SectionName);
        Assert.Equal(expected, options.SlowRequestThresholdMs);
    }

    [Fact]
    public void Cross_cutting_registration_uses_the_positive_default_when_request_settings_are_missing()
    {
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddShineMusicCrossCutting(configuration);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IStartupValidator>().Validate();

        Assert.Equal(2000, provider.GetRequiredService<IOptions<RequestLoggingOptions>>().Value.SlowRequestThresholdMs);
    }

    [Theory]
    [InlineData("Development", "0")]
    [InlineData("Development", "-1")]
    [InlineData("Production", "0")]
    [InlineData("Production", "-1")]
    public void Cross_cutting_startup_validation_rejects_nonpositive_request_thresholds(
        string environmentName, string threshold)
    {
        using var configuration = LoadApiConfiguration(environmentName, new Dictionary<string, string?>
        {
            ["Logging:Requests:SlowRequestThresholdMs"] = threshold
        });
        var services = new ServiceCollection();
        services.AddShineMusicCrossCutting(configuration);
        using var provider = services.BuildServiceProvider();

        var exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Equal(typeof(RequestLoggingOptions), exception.OptionsType);
        Assert.Contains("Logging:Requests:SlowRequestThresholdMs", string.Join("; ", exception.Failures));
    }

    private static ConfigurationRoot LoadApiConfiguration(
        string environmentName, IDictionary<string, string?>? overrides = null)
    {
        var builder = new ConfigurationBuilder()
            .SetBasePath(FindApiDirectory())
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddJsonFile($"appsettings.{environmentName}.json", optional: false, reloadOnChange: false);
        if (overrides is not null) builder.AddInMemoryCollection(overrides);
        return (ConfigurationRoot)builder.Build();
    }

    private static string FindApiDirectory([CallerFilePath] string sourceFilePath = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory(), Path.GetDirectoryName(sourceFilePath)! })
        {
            for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
            {
                foreach (var candidate in new[]
                {
                    Path.Combine(directory.FullName, "ShineMusic.Api"),
                    Path.Combine(directory.FullName, "ShineMusicApi", "ShineMusic.Api")
                })
                {
                    // Require the source project so copied output appsettings cannot hide a regression.
                    if (File.Exists(Path.Combine(candidate, "ShineMusic.Api.csproj"))
                        && File.Exists(Path.Combine(candidate, "appsettings.json")))
                        return candidate;
                }
            }
        }
        throw new DirectoryNotFoundException("Could not locate the repository ShineMusic.Api project and appsettings.");
    }

    private static string ReadLogs(string root, string category) => string.Join(Environment.NewLine,
        Directory.EnumerateFiles(Path.Combine(root, category), "*.log").Select(File.ReadAllText));

    private sealed record LogEntry(string Category, LogLevel Level, string Message);

    // LoggerFactory applies the actual Console provider rules; this provider only captures delivered events.
    [ProviderAlias("Console")]
    private sealed class CapturingConsoleProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(string categoryName, ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new LogEntry(categoryName, logLevel, formatter(state, exception)));
    }
}
