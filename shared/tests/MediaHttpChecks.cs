using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ShineMusic.MediaTools.Testing;

internal static class MediaHttpChecks
{
    internal static async Task RunAsync<TService>(TService service, Action<WebApplication> map, object request, byte[] expected)
        where TService : class
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(service);
        await using var app = builder.Build();
        map(app);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await app.StartAsync(deadline.Token);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var created = await client.PostAsJsonAsync("/downloads", request, deadline.Token);
            if (created.StatusCode != HttpStatusCode.Created)
                throw new InvalidOperationException($"Download endpoint returned {created.StatusCode}.");
            using var document = JsonDocument.Parse(await created.Content.ReadAsStringAsync(deadline.Token));
            var fileUrl = document.RootElement.GetProperty("fileUrl").GetString();
            using var range = new HttpRequestMessage(HttpMethod.Get, fileUrl);
            range.Headers.Range = new RangeHeaderValue(0, 15);
            using var response = await client.SendAsync(range, deadline.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
            if (response.StatusCode != HttpStatusCode.PartialContent || !bytes.SequenceEqual(expected.Take(16))
                || response.Content.Headers.ContentRange is not { From: 0, To: 15 } contentRange
                || contentRange.Length != expected.Length)
                throw new InvalidOperationException("The real download endpoint did not serve the requested verified byte range.");
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
