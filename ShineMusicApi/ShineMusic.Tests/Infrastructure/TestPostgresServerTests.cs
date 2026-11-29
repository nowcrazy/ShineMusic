using Npgsql;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class TestPostgresServerTests
{
    [Fact]
    public void Explicit_test_connection_does_not_start_a_container()
    {
        var connection = TestPostgresServer.ResolveConnectionString(
            "Host=127.0.0.1;Port=45439;Database=shinemusic_test_explicit;Username=test;Password=private",
            () => throw new InvalidOperationException("Docker must not be used for explicit connections."));

        var parsed = new NpgsqlConnectionStringBuilder(connection);
        Assert.Equal("shinemusic_test_explicit", parsed.Database);
        Assert.Equal(45439, parsed.Port);
        Assert.Equal("private", parsed.Password);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Missing_connection_uses_the_isolated_server(string? configured)
    {
        var calls = 0;
        var connection = TestPostgresServer.ResolveConnectionString(configured, () =>
        {
            calls++;
            return "Host=127.0.0.1;Database=shinemusic_test_automatic";
        });

        Assert.Equal(1, calls);
        Assert.Equal("shinemusic_test_automatic", new NpgsqlConnectionStringBuilder(connection).Database);
    }

    [Theory]
    [InlineData("Host=localhost;Database=shinemusic;Password=private")]
    [InlineData("Host=localhost;Password=private")]
    [InlineData("Password=private;InvalidOption=value")]
    public void Unsafe_or_invalid_explicit_connection_fails_without_fallback_or_secrets(string configured)
    {
        var fallbackCalled = false;
        var error = Assert.Throws<InvalidOperationException>(() =>
            TestPostgresServer.ResolveConnectionString(configured, () =>
            {
                fallbackCalled = true;
                return "Host=localhost;Database=shinemusic_test_fallback";
            }));

        Assert.False(fallbackCalled);
        Assert.Contains("SHINEMUSIC_TEST_POSTGRES_CONNECTION", error.Message);
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData("127.0.0.1:49153", 49153)]
    [InlineData("127.0.0.1:65535\n", 65535)]
    public void Automatic_ports_are_read_from_localhost_only(string binding, int expected) =>
        Assert.Equal(expected, TestPostgresServer.ReadHostPort(binding));

    [Theory]
    [InlineData("0.0.0.0:49153")]
    [InlineData("[::]:49153")]
    [InlineData("127.0.0.1:0")]
    [InlineData("127.0.0.1:65536")]
    [InlineData("127.0.0.1:49153\n127.0.0.1:49154")]
    public void Unexpected_port_bindings_are_rejected(string binding) =>
        Assert.Throws<InvalidOperationException>(() => TestPostgresServer.ReadHostPort(binding));
}
