using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using ShineMusic.Api.Application;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class PlaybackTicketsTests
{
    private static readonly Guid TrackId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid UserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid SessionId = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public void Ticket_is_scoped_to_track_and_session_and_expires()
    {
        var clock = new ManualClock(Now);
        var tickets = new PlaybackTickets(new EphemeralDataProtectionProvider(), clock);
        var principal = Principal(Now.AddMinutes(15));

        var grant = tickets.Issue(TrackId, principal);

        Assert.NotNull(grant);
        Assert.Equal(300, grant!.ExpiresInSeconds);
        Assert.NotNull(tickets.Read(grant.Ticket, TrackId));
        Assert.Null(tickets.Read(grant.Ticket, Guid.NewGuid()));

        clock.Now = Now.AddMinutes(6);
        Assert.Null(tickets.Read(grant.Ticket, TrackId));
    }

    [Fact]
    public void Ticket_lifetime_is_capped_by_bearer_expiry_and_rejects_anonymous()
    {
        var tickets = new PlaybackTickets(new EphemeralDataProtectionProvider(), new ManualClock(Now));

        var shortGrant = tickets.Issue(TrackId, Principal(Now.AddSeconds(20)));
        Assert.NotNull(shortGrant);
        Assert.InRange(shortGrant!.ExpiresInSeconds, 18, 20);

        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        Assert.Null(tickets.Issue(TrackId, anonymous));
    }

    private static ClaimsPrincipal Principal(DateTimeOffset expiresAt) => new(new ClaimsIdentity(
    [
        new Claim(JwtRegisteredClaimNames.Sub, UserId.ToString()),
        new Claim(JwtRegisteredClaimNames.Sid, SessionId.ToString()),
        new Claim(JwtRegisteredClaimNames.Exp, expiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))
    ], "Test"));

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
