using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShineMusic.Api.Controllers;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class ApiResponseEnvelopeTests
{
    [Theory]
    [InlineData("object")]
    [InlineData("array")]
    [InlineData("page")]
    [InlineData("already-wrapped")]
    [InlineData("mvc")]
    public async Task Success_preserves_the_original_payload_inside_exactly_one_envelope(string action)
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/response-contract/{action}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(2, root.EnumerateObject().Count());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        var data = root.GetProperty("data");
        if (action == "array") Assert.Equal(new[] { "one", "two" }, data.EnumerateArray().Select(item => item.GetString()));
        else if (action == "page")
        {
            Assert.Equal(2, data.GetProperty("page").GetInt32());
            Assert.Equal(11, data.GetProperty("total").GetInt32());
            Assert.Equal("one", Assert.Single(data.GetProperty("items").EnumerateArray()).GetString());
        }
        else Assert.Equal("ok", data.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/app/v1/system/capabilities")]
    [InlineData("/api/v1/system/capabilities")]
    public async Task Health_and_business_system_routes_use_the_wire_envelope(string path)
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("error").ValueKind);
        var data = json.RootElement.GetProperty("data");
        if (path == "/health") Assert.Equal("ok", data.GetProperty("status").GetString());
        else Assert.Equal(JsonValueKind.True, data.GetProperty("anonymousPlayback").ValueKind);
    }

    [Theory]
    [InlineData("business-error", 409, "resource_conflict")]
    [InlineData("unauthorized", 401, "authentication_required")]
    [InlineData("missing", 404, "resource_not_found")]
    [InlineData("bare-error", 429, "rate_limited")]
    [InlineData("problem", 400, "validation_error")]
    [InlineData("throws", 500, "internal_error")]
    [InlineData("partial-throws", 500, "internal_error")]
    public async Task All_error_origins_keep_status_and_have_null_data_and_trace(string action, int status, string code)
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/response-contract/{action}");
        Assert.Equal(status, (int)response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, json.RootElement.EnumerateObject().Count());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("data").ValueKind);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task Automatic_model_validation_uses_the_error_envelope()
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/response-contract/validate", new { });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("data").ValueKind);
        Assert.Equal(ErrorCodes.ValidationError, json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("GET", "no-content", 204)]
    [InlineData("GET", "not-modified", 304)]
    [InlineData("HEAD", "object", 200)]
    [InlineData("HEAD", "throws", 500)]
    [InlineData("HEAD", "missing", 404)]
    public async Task Bodyless_responses_remain_empty(string method, string action, int status)
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/response-contract/{action}");
        using var response = await client.SendAsync(request);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("application/octet-stream")]
    [InlineData("audio/mp4")]
    [InlineData("image/png")]
    public async Task Files_and_ranges_retain_original_bytes_headers_and_status(string contentType)
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/response-contract/file?contentType=" + contentType);
        request.Headers.Range = new RangeHeaderValue(2, 5);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("bytes 2-5/10", response.Content.Headers.ContentRange?.ToString());
        Assert.Equal("2345", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Binary_writes_reach_the_original_stream_before_the_endpoint_finishes()
    {
        using var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        using var destination = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "GET";
        context.Response.Body = destination;
        var middleware = new ApiResponseEnvelopeMiddleware(async current =>
        {
            current.Response.ContentType = "audio/mp4";
            await current.Response.Body.WriteAsync("first"u8.ToArray());
            Assert.Equal(5, destination.Length);
            await current.Response.Body.WriteAsync("second"u8.ToArray());
        });
        await middleware.InvokeAsync(context);
        Assert.Equal("firstsecond", Encoding.UTF8.GetString(destination.ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Large_success_json_does_not_allocate_another_complete_payload_copy(bool alreadyWrapped)
    {
        using var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        var value = new string('x', 4 * 1024 * 1024);
        var payload = Encoding.UTF8.GetBytes(alreadyWrapped
            ? "{\"data\":{\"value\":\"" + value + "\"},\"error\":null}"
            : "{\"value\":\"" + value + "\"}");
        var middleware = new ApiResponseEnvelopeMiddleware(async current =>
        {
            current.Response.ContentType = "application/json";
            await current.Response.Body.WriteAsync(payload);
        });

        // Warm serializer metadata and pooled output buffers before measuring the
        // unavoidable input buffer. Stream.Null keeps this path on one thread.
        await middleware.InvokeAsync(CreateContext());
        await middleware.InvokeAsync(CreateContext());
        var context = CreateContext();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var operation = middleware.InvokeAsync(context);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(operation.IsCompletedSuccessfully);
        await operation;

        // There is one response-sized MemoryStream allocation. A JsonElement.Clone
        // adds another response-sized byte array and exceeds this generous budget.
        Assert.InRange(allocated, 0, payload.LongLength + payload.LongLength / 2);

        DefaultHttpContext CreateContext()
        {
            var current = new DefaultHttpContext { RequestServices = services };
            current.Request.Method = "GET";
            current.Response.Body = Stream.Null;
            return current;
        }
    }

    [Fact]
    public async Task Json_download_and_swagger_document_are_left_in_their_original_format()
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        foreach (var path in new[] { "/swagger/v1/swagger.json", "/api/response-contract/json-file" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal("{\"raw\":true}", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Json_is_normalized_before_compression()
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip");
        using var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("gzip", response.Content.Headers.ContentEncoding);
        await using var compressed = await response.Content.ReadAsStreamAsync();
        await using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var json = await JsonDocument.ParseAsync(gzip);
        Assert.Equal("ok", json.RootElement.GetProperty("data").GetProperty("status").GetString());
    }

    private static async Task<WebApplication> Start()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:SigningKey"] = "Envelope-Contract-Test-Signing-Key-0123456789",
            ["Cors:AllowedOrigins:0"] = "https://music.example"
        });
        builder.Services.AddShineMusicCrossCutting(builder.Configuration);
        builder.Services.Configure<FeatureOptions>(options => options.AnonymousPlayback = true);
        builder.Services.AddShineMusicControllers();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(SystemController).Assembly)
            .AddApplicationPart(typeof(ResponseContractController).Assembly)
            .ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new ContractControllers()));
        builder.Services.AddShineMusicAuthentication(builder.Configuration);
        builder.Services.AddShineMusicCors(builder.Configuration, builder.Environment);
        var app = builder.Build();
        app.UseShineMusicPipeline();
        const string prefix = "/api/response-contract/";
        app.MapMethods(prefix + "object", ["GET", "HEAD"], ResponseContractController.DynamicObject);
        app.MapGet(prefix + "array", ResponseContractController.Array);
        app.MapGet(prefix + "page", ResponseContractController.Page);
        app.MapGet(prefix + "already-wrapped", ResponseContractController.AlreadyWrapped);
        app.MapGet(prefix + "bare-error", ResponseContractController.BareError);
        app.MapGet(prefix + "problem", ResponseContractController.ProblemResult);
        app.MapGet(prefix + "unauthorized", ResponseContractController.UnauthorizedResult).RequireAuthorization();
        app.MapMethods(prefix + "throws", ["GET", "HEAD"], ResponseContractController.Throws);
        app.MapGet(prefix + "no-content", ResponseContractController.NoContentResult);
        app.MapGet(prefix + "not-modified", ResponseContractController.NotModified);
        app.MapGet(prefix + "file", ResponseContractController.FileResult);
        app.MapGet(prefix + "json-file", ResponseContractController.JsonFile);
        app.MapGet("/swagger/v1/swagger.json", () => Results.Json(new { raw = true }));
        await app.StartAsync();
        return app;
    }

    private sealed class ContractControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.Where(type => type.AsType() != typeof(ResponseContractController)
                && type.AsType() != typeof(SystemController)).ToArray()) feature.Controllers.Remove(controller);
        }
    }
}

[ApiController]
[Route("/api/response-contract")]
public sealed class ResponseContractController : ControllerBase
{
    [HttpGet("object"), HttpHead("object")]
    public static IResult DynamicObject() => Results.Ok(new HealthStatusDto("ok"));
    [HttpGet("mvc")]
    public IActionResult Mvc() => Ok(new HealthStatusDto("ok"));
    [HttpGet("array")]
    public static IResult Array() => Results.Ok(new[] { "one", "two" });
    [HttpGet("page")]
    public static IResult Page() => Results.Ok(new PageResult<string>(["one"], 2, 10, 11));
    [HttpGet("already-wrapped")]
    public static IResult AlreadyWrapped() => Results.Ok(new ApiResponse<HealthStatusDto>(new("ok"), null));
    [HttpGet("business-error")]
    public IResult BusinessError() => ApiResults.Conflict(HttpContext, "duplicate");
    [HttpGet("bare-error")]
    public static IResult BareError() => Results.StatusCode(429);
    [HttpGet("problem")]
    public static IResult ProblemResult() => Results.Problem("invalid", statusCode: 400);
    [Authorize, HttpGet("unauthorized")]
    public static IResult UnauthorizedResult() => Results.Ok();
    [HttpGet("throws"), HttpHead("throws")]
    public static IResult Throws() => throw new InvalidOperationException("private exception detail");
    [HttpGet("partial-throws")]
    public async Task PartialThrows()
    {
        Response.ContentType = "application/json";
        await Response.WriteAsync("{\"partial\":");
        throw new InvalidOperationException("private exception detail");
    }
    [HttpPost("validate")]
    public IActionResult Validate(RequiredName value) => Ok(value);
    [HttpGet("no-content")]
    public static IResult NoContentResult() => Results.NoContent();
    [HttpGet("not-modified")]
    public static IResult NotModified() => Results.StatusCode(304);
    [HttpGet("file")]
    public static IResult FileResult([FromQuery] string contentType) => Results.File("0123456789"u8.ToArray(), contentType,
        lastModified: DateTimeOffset.UnixEpoch, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"file\""),
        enableRangeProcessing: true);
    [HttpGet("json-file")]
    public static IResult JsonFile() => Results.File("{\"raw\":true}"u8.ToArray(), "application/json", "data.json");
}

public sealed record RequiredName([param: Required] string Name);
