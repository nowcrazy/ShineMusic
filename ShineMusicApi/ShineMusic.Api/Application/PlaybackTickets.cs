using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using ShineMusic.Api.Extensions;

namespace ShineMusic.Api.Application;

/// <summary>Scoped to a single stream. A ticket never authenticates the HTTP request for other endpoints.</summary>
public sealed class PlaybackTickets(IDataProtectionProvider provider, TimeProvider clock)
{
    private const int LifetimeSeconds = 300;
    private readonly IDataProtector _protector = provider.CreateProtector("ShineMusic.PlaybackTicket.v1");

    public sealed record Grant(string Ticket, int ExpiresInSeconds);
    internal sealed record Scope(Guid TrackId, Guid UserId, Guid SessionId, long ExpiresAt);

    internal Grant? Issue(Guid trackId, ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true || !principal.TryGetUserId(out var userId)
            || !Guid.TryParse(principal.FindFirstValue(JwtRegisteredClaimNames.Sid), out var sessionId)
            || !long.TryParse(principal.FindFirstValue(JwtRegisteredClaimNames.Exp),
                NumberStyles.None, CultureInfo.InvariantCulture, out var tokenExpiry))
            return null;

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var expires = Math.Min(now + LifetimeSeconds, tokenExpiry);
        if (principal.FindFirstValue("admin_until_utc") is { } temporaryGrant)
        {
            if (!DateTimeOffset.TryParse(temporaryGrant, CultureInfo.InvariantCulture, DateTimeStyles.None, out var until))
                return null;
            expires = Math.Min(expires, until.ToUnixTimeSeconds());
        }
        if (expires <= now) return null;

        var scope = new Scope(trackId, userId, sessionId, expires);
        return new Grant(_protector.Protect(JsonSerializer.Serialize(scope)), (int)(expires - now));
    }

    internal Scope? Read(string? ticket, Guid trackId)
    {
        if (ticket is not { Length: > 0 and <= 2048 }) return null;
        try
        {
            var scope = JsonSerializer.Deserialize<Scope>(_protector.Unprotect(ticket));
            return scope is not null && scope.TrackId == trackId && scope.ExpiresAt > clock.GetUtcNow().ToUnixTimeSeconds()
                ? scope : null;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException or JsonException)
        {
            return null;
        }
    }
}
