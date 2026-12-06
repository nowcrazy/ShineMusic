using Microsoft.Extensions.Logging;
using ShineMusic.Repository.Data;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlLoggingPrivacyCollection
{
    public const string Name = "SQL logging privacy";
}

/// <summary>直接执行生产 AOP 回调验证日志隐私，不打开数据库连接。</summary>
[Collection(SqlLoggingPrivacyCollection.Name)]
public sealed class SqlLoggingPrivacyTests : IDisposable
{
    private const string LegacyTimestampSwitch = "Npgsql.EnableLegacyTimestampBehavior";
    private readonly bool _originalLegacyTimestampBehavior =
        AppContext.TryGetSwitch(LegacyTimestampSwitch, out var enabled) && enabled;

    // AppContext cannot unset a switch; an absent switch is restored to its disabled behavior.
    public void Dispose() => AppContext.SetSwitch(LegacyTimestampSwitch, _originalLegacyTimestampBehavior);

    [Fact]
    public void Sql_log_keeps_template_and_parameter_names_without_formatting_values()
    {
        using var factory = new CapturingLoggerFactory();
        using var db = CreateClient(factory);
        const string sql = "SELECT id FROM users WHERE email = @email AND token_hash = @token";
        const string email = "private-user@example.test";
        const string token = "test-secret-token-never-log";
        var longValue = new string('X', 1000);
        var opaque = new UnformattableValue();
        var parameters = new[]
        {
            new SugarParameter("@email", email),
            new SugarParameter("@token", token),
            new SugarParameter("@long_value", longValue),
            new SugarParameter("@opaque", opaque)
        };

        db.CurrentConnectionConfig.AopEvents.OnLogExecuting(sql, parameters);

        var message = Assert.Single(factory.Logger.Messages);
        Assert.Equal(LogLevel.Debug, Assert.Single(factory.Logger.Levels));
        Assert.Contains(sql, message);
        Assert.Contains("ParameterNames: @email; @token; @long_value; @opaque", message);
        Assert.DoesNotContain(email, message);
        Assert.DoesNotContain(token, message);
        Assert.DoesNotContain(longValue[..64], message);
        Assert.False(opaque.WasFormatted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sql_without_parameters_still_logs(bool useNull)
    {
        using var factory = new CapturingLoggerFactory();
        using var db = CreateClient(factory);

        db.CurrentConnectionConfig.AopEvents.OnLogExecuting("SELECT 1", useNull ? null! : []);

        var message = Assert.Single(factory.Logger.Messages);
        Assert.Equal(LogLevel.Debug, Assert.Single(factory.Logger.Levels));
        Assert.Contains("SELECT 1", message);
        Assert.Contains("ParameterNames: (none)", message);
    }

    [Theory]
    [InlineData(LogLevel.Information)]
    [InlineData(LogLevel.None)]
    public void Disabled_debug_logging_skips_sql_but_still_resets_legacy_timestamp_behavior(LogLevel minimumLevel)
    {
        using var factory = new CapturingLoggerFactory();
        factory.Logger.MinimumLevel = minimumLevel;
        using var db = CreateClient(factory);
        var opaque = new UnformattableValue();
        Assert.False(factory.Logger.IsEnabled(LogLevel.Debug));
        Assert.Equal(minimumLevel == LogLevel.Information, factory.Logger.IsEnabled(LogLevel.Information));
        AppContext.SetSwitch(LegacyTimestampSwitch, true);

        db.CurrentConnectionConfig.AopEvents.OnLogExecuting("SELECT @value", [new SugarParameter("@value", opaque)]);

        Assert.Empty(factory.Logger.Messages);
        Assert.Empty(factory.Logger.Levels);
        Assert.False(opaque.WasFormatted);
        Assert.True(AppContext.TryGetSwitch(LegacyTimestampSwitch, out var legacyTimestampBehavior));
        Assert.False(legacyTimestampBehavior);
    }

    [Fact]
    public void Logging_failure_does_not_interrupt_database_callback()
    {
        using var factory = new CapturingLoggerFactory();
        factory.Logger.ThrowOnLog = true;
        using var db = CreateClient(factory);

        var exception = Record.Exception(() => db.CurrentConnectionConfig.AopEvents.OnLogExecuting("SELECT @value", [new SugarParameter("@value", "private")]));

        Assert.Null(exception);
    }

    private static SqlSugarClient CreateClient(ILoggerFactory factory) => SqlSugarFactory.Create(
        "Host=127.0.0.1;Database=unused_logging_test;Username=test;Password=test", factory);

    private sealed class UnformattableValue
    {
        public bool WasFormatted { get; private set; }

        public override string ToString()
        {
            WasFormatted = true;
            throw new InvalidOperationException("Parameter values must never be formatted for logging.");
        }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public CapturingLogger Logger { get; } = new();
        public ILogger CreateLogger(string categoryName) => Logger;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public List<LogLevel> Levels { get; } = [];
        public LogLevel MinimumLevel { get; set; } = LogLevel.Debug;
        public bool ThrowOnLog { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= MinimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (ThrowOnLog)
                throw new InvalidOperationException("Injected log failure.");
            Messages.Add(formatter(state, exception));
            Levels.Add(logLevel);
        }
    }
}
