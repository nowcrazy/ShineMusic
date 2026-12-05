using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Identity;

public sealed class TokenServiceTests
{
    [Fact]
    public void Refresh_expiry_uses_per_client_sliding_windows_and_legacy_fallback()
    {
        var options = new AuthOptions
        {
            SigningKey = "Token-Service-Unit-Test-Key-0123456789-abcdef",
            RefreshTokenDays = 30,
            AppRefreshTokenDays = 90,
            WebRefreshTokenDays = 30
        };
        var service = new TokenService(Options.Create(options));
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(now.AddDays(90), service.GetRefreshTokenExpiry(now, AuthClientTypes.App));
        Assert.Equal(now.AddDays(30), service.GetRefreshTokenExpiry(now, AuthClientTypes.Web));
        Assert.Equal(now.AddDays(30), service.GetRefreshTokenExpiry(now));
    }
}
