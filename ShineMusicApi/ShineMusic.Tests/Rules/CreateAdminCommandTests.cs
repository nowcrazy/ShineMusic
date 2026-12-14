using ShineMusic.Api.Services;
using Xunit;

namespace ShineMusic.Tests.Rules;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CreateAdminCommandEnvironmentCollection
{
    public const string Name = "Create admin command environment";
}

[Collection(CreateAdminCommandEnvironmentCollection.Name)]
public sealed class CreateAdminCommandTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Redirected_input_requires_password_confirmation_before_database_access(string? confirmation)
    {
        // The command must fail rather than trying to read a hidden password from a redirected terminal.
        Assert.True(Console.IsInputRedirected, "Run these command tests with redirected standard input.");
        await AssertRejectedBeforeDatabaseAccessAsync(confirmation, "管理员信息不完整");
    }

    [Theory]
    [InlineData("different-test-password")]
    [InlineData("TEST-only-password")]
    [InlineData(" test-only-password")]
    [InlineData("test-only-password ")]
    public Task Password_confirmation_must_match_exactly_before_database_access(string confirmation) =>
        AssertRejectedBeforeDatabaseAccessAsync(confirmation, "两次输入的密码不一致");

    private static async Task AssertRejectedBeforeDatabaseAccessAsync(string? confirmation, string expectedError)
    {
        var values = new Dictionary<string, string?>
        {
            ["ADMIN_EMAIL"] = "initialization-test@example.invalid",
            ["ADMIN_USERNAME"] = "initialization-test",
            ["ADMIN_NAME"] = "初始化测试",
            ["ADMIN_PASSWORD"] = "test-only-password",
            ["ADMIN_PASSWORD_CONFIRMATION"] = confirmation
        };
        var previousValues = values.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        var previousError = Console.Error;
        using var error = new StringWriter();
        try
        {
            foreach (var (name, value) in values)
                Environment.SetEnvironmentVariable(name, value);
            Console.SetError(error);

            // Null dependencies ensure any attempt to start a transaction or create a user fails the test.
            var command = new CreateAdminCommand(null!, null!);
            Assert.False(await command.ExecuteAsync());
            Assert.Contains(expectedError, error.ToString());
            Assert.DoesNotContain("test-only-password", error.ToString());
        }
        finally
        {
            Console.SetError(previousError);
            foreach (var (name, value) in previousValues)
                Environment.SetEnvironmentVariable(name, value);
        }
    }
}
