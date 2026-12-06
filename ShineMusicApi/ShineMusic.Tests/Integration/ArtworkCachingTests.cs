using System.Net;
using ShineMusic.Model.Entities;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class ArtworkCachingTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Fact]
    public async Task Public_artwork_revalidates_and_stops_serving_when_unpublished()
    {
        var relativePath = $"artwork/{Guid.NewGuid():N}.png";
        var fullPath = Path.Combine(host.TemporaryRoot, "library", relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6kykAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(fullPath, image);
        File.SetLastWriteTimeUtc(fullPath, DateTime.UtcNow.AddMinutes(-2));
        var artwork = new Artwork { StorageKey = relativePath, ContentType = "image/png" };
        host.Db.Insertable(artwork).ExecuteCommand();
        var collection = new EditorialCollection { Title = "Cache validation", ArtworkId = artwork.Id, IsPublished = true };
        host.Db.Insertable(collection).ExecuteCommand();
        var url = $"/api/v1/artwork/{artwork.Id}";

        using var first = await host.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(image, await first.Content.ReadAsByteArrayAsync());
        Assert.True(first.Headers.CacheControl?.Private);
        Assert.True(first.Headers.CacheControl?.NoCache);
        Assert.False(first.Headers.CacheControl?.NoStore ?? false);
        var etag = Assert.IsType<System.Net.Http.Headers.EntityTagHeaderValue>(first.Headers.ETag);
        var modified = Assert.IsType<DateTimeOffset>(first.Content.Headers.LastModified);

        using var byTag = new HttpRequestMessage(HttpMethod.Get, url);
        byTag.Headers.IfNoneMatch.Add(etag);
        using var unchanged = await host.Client.SendAsync(byTag);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        Assert.Empty(await unchanged.Content.ReadAsByteArrayAsync());
        Assert.Equal(etag, unchanged.Headers.ETag);
        Assert.True(unchanged.Headers.CacheControl?.NoCache);

        using var byDate = new HttpRequestMessage(HttpMethod.Get, url);
        byDate.Headers.IfModifiedSince = modified;
        using var dateUnchanged = await host.Client.SendAsync(byDate);
        Assert.Equal(HttpStatusCode.NotModified, dateUnchanged.StatusCode);

        // Keep the same byte length: an updated timestamp must invalidate the old validator too.
        var replacement = image.ToArray();
        replacement[^1] ^= 1;
        await File.WriteAllBytesAsync(fullPath, replacement);
        File.SetLastWriteTimeUtc(fullPath, DateTime.UtcNow.AddMinutes(-1));
        using var oldValidator = new HttpRequestMessage(HttpMethod.Get, url);
        oldValidator.Headers.IfNoneMatch.Add(etag);
        oldValidator.Headers.IfModifiedSince = modified;
        using var changed = await host.Client.SendAsync(oldValidator);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(etag, changed.Headers.ETag);
        Assert.Equal(replacement, await changed.Content.ReadAsByteArrayAsync());

        host.Db.Updateable<EditorialCollection>()
            .SetColumns(item => item.IsPublished == false)
            .Where(item => item.Id == collection.Id).ExecuteCommand();
        using var revokedRequest = new HttpRequestMessage(HttpMethod.Get, url);
        revokedRequest.Headers.IfNoneMatch.Add(changed.Headers.ETag!);
        using var revoked = await host.Client.SendAsync(revokedRequest);
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
    }
}
