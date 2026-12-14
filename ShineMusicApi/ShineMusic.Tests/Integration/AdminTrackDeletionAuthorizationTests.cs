using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

public sealed class AdminTrackDeletionAuthorizationTests
{
    [Theory]
    [InlineData(null, 401)]
    [InlineData("user", 403)]
    public async Task Non_administrators_cannot_reach_track_deletion(string? role, int expectedStatus)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        // MVC infers service parameters from DI. Rejected requests must never resolve them.
        builder.Services.AddScoped<ISqlSugarClient>(_ => throw new InvalidOperationException("Unexpected database access."));
        builder.Services.AddScoped<StorageGovernanceService>(_ => throw new InvalidOperationException("Unexpected storage access."));
        builder.Services.AddScoped<LibraryStoragePaths>(_ => throw new InvalidOperationException("Unexpected path lookup."));
        builder.Services.AddControllers().AddApplicationPart(typeof(StorageManagementController).Assembly)
            .ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new StorageOnly()));
        builder.Services.AddAuthentication("TrackDeletionTest")
            .AddScheme<AuthenticationSchemeOptions, TestAuthentication>("TrackDeletionTest", _ => { });
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/admin/tracks/{Guid.NewGuid()}");
        if (role is not null) request.Headers.Add("X-Test-Role", role);

        using var response = await client.SendAsync(request);

        Assert.Equal(expectedStatus, (int)response.StatusCode);
    }

    private sealed class StorageOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.Where(type => type.AsType() != typeof(StorageManagementController)).ToArray())
                feature.Controllers.Remove(controller);
        }
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Test-Role"].ToString();
            if (role != "user") return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
