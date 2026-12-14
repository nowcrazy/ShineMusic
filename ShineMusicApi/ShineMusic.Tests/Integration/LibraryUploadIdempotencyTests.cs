using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Tests.Acceptance;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

public sealed class LibraryUploadIdempotencyTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;
    private readonly Guid owner = Guid.NewGuid();
    private readonly string key = Guid.NewGuid().ToString("D");
    private readonly string root = Directory.CreateTempSubdirectory("shine-upload-replay-").FullName;
    private readonly IOptions<UploadOptions> options = Options.Create(new UploadOptions
        { AllowedFormats = ["flac"], MaxFileSizeBytes = 1024 });
    private readonly ImportStagingService staging;
    private readonly UploadChainBus bus = new();

    public LibraryUploadIdempotencyTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(LibraryUploadReceipt), typeof(LibraryImportBatch), typeof(LibraryImportItem),
            typeof(MediaAsset), typeof(SongRequestRecord), typeof(MessageOutboxEntry), typeof(AdminAuditEntry));
        var paths = new QuarantineStoragePaths(Options.Create(new StorageOptions { QuarantineRoot = root }),
            new TestEnvironment { ContentRootPath = root });
        staging = new ImportStagingService(paths, options);
    }

    [Fact]
    public async Task Lost_response_can_be_retried_without_replacing_the_original_files_or_republishing()
    {
        // Simulate the caller losing its response. Only the committed database identifies the batch.
        _ = await Upload(owner, key);
        var original = Assert.Single(db.Queryable<LibraryImportItem>().ToList());
        var replay = Accepted(await Upload(owner, key));
        Assert.Equal(original.BatchId, replay.Id);
        Assert.Equal(original.Id, Assert.Single(replay.Items).Id);
        Assert.Equal("audio", await File.ReadAllTextAsync(Path.Combine(root, original.SourceStorageKey)));
        Assert.Equal("lyrics", await File.ReadAllTextAsync(Path.Combine(root, Path.ChangeExtension(original.SourceStorageKey, ".lrc"))));
        AssertSingleSubmission(replay);
    }

    [Fact]
    public async Task Reusing_a_key_with_a_changed_file_or_song_request_conflicts_without_damaging_the_receipt()
    {
        var song = new SongRequestRecord
        {
            Title = "Song", NormalizedTitle = "song", ArtistName = "Singer", NormalizedArtistName = "singer",
            CreatedByUserId = owner
        };
        db.Insertable(song).ExecuteCommand();
        var original = Accepted(await Upload(owner, key));
        Assert.Equal(409, Status(await Upload(owner, key, audio: "other")));
        Assert.Equal(409, Status(await Upload(owner, key, lyrics: "edited")));
        Assert.Equal(409, Status(await Upload(owner, key, name: "renamed")));
        Assert.Equal(409, Status(await Upload(owner, key, songRequestId: song.Id)));
        Assert.Equal(original.Id, Accepted(await Upload(owner, key)).Id);
        AssertSingleSubmission(original);
    }

    [Fact]
    public async Task Concurrent_identical_submissions_share_one_batch_audit_and_outbox_set()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<LibraryImportBatchDto> Submit()
        {
            await start.Task;
            return Accepted(await Upload(owner, key, includeSecond: true));
        }

        var submissions = Enumerable.Range(0, 4).Select(_ => Submit()).ToArray();
        start.SetResult();
        var replies = await Task.WhenAll(submissions);
        Assert.All(replies, reply => Assert.Equal(replies[0].Id, reply.Id));
        Assert.Equal(2, replies[0].Items.Count);
        AssertSingleSubmission(replies[0]);
    }

    [Fact]
    public async Task Keys_are_scoped_to_the_actor_and_a_rejected_request_does_not_reserve_a_key()
    {
        var other = Guid.NewGuid();
        var first = Accepted(await Upload(owner, key));
        Assert.Equal(409, Status(await Upload(other, key)));
        Assert.Equal(409, Status(await Upload(owner, Guid.NewGuid().ToString("D"))));
        AssertSingleSubmission(first);

        var second = Accepted(await Upload(other, key, audio: "other"));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.Id, Accepted(await Upload(owner, key)).Id);
        Assert.Equal(second.Id, Accepted(await Upload(other, key, audio: "other")).Id);
        var receipts = db.Queryable<LibraryUploadReceipt>().ToList();
        Assert.Equal(2, receipts.Count);
        Assert.Equal(first.Id, Assert.Single(receipts, r => r.OwnerId == owner).BatchId);
        Assert.Equal(second.Id, Assert.Single(receipts, r => r.OwnerId == other).BatchId);
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(root, "uploads")).Length);
    }

    [Fact]
    public async Task Batch_history_and_details_are_visible_only_to_the_initiating_admin()
    {
        var other = Guid.NewGuid();
        var first = Accepted(await Upload(owner, key));
        var second = Accepted(await Upload(other, key, audio: "other"));
        var fulfillment = Options.Create(new SongRequestFulfillmentOptions());

        foreach (var (actor, mine, theirs) in new[] { (owner, first, second), (other, second, first) })
        {
            var controller = Controller(actor);
            var history = await controller.ListBatches(db, fulfillment, null, pageSize: 1);
            var page = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(history).Value, WebJson);
            Assert.Equal(1, page.GetProperty("total").GetInt32());
            Assert.Equal(mine.Id, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            var detail = await controller.GetBatch(mine.Id, db, fulfillment, default);
            Assert.Equal(mine.Id, Assert.IsType<LibraryImportBatchDto>(Assert.IsAssignableFrom<IValueHttpResult>(detail).Value).Id);
            Assert.Equal(404, Status(await controller.GetBatch(theirs.Id, db, fulfillment, default)));
        }
    }

    [Fact]
    public async Task Invalid_key_is_rejected_and_legacy_clients_keep_hash_conflict_behavior()
    {
        Assert.Equal(400, Status(await Upload(owner, "invalid-key")));
        Assert.Empty(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
        var batch = Accepted(await Upload(owner, null));
        Assert.Equal(409, Status(await Upload(owner, null)));
        Assert.Empty(db.Queryable<LibraryUploadReceipt>().ToList());
        Assert.Equal(batch.Id, db.Queryable<LibraryImportBatch>().Single().Id);
        Assert.Single(Directory.GetDirectories(Path.Combine(root, "uploads")));
    }

    private void AssertSingleSubmission(LibraryImportBatchDto batch)
    {
        var receipt = Assert.Single(db.Queryable<LibraryUploadReceipt>().ToList());
        Assert.Equal(owner, receipt.OwnerId);
        Assert.Equal(Guid.Parse(key), receipt.RequestKey);
        Assert.Equal(batch.Id, receipt.BatchId);
        Assert.Equal(batch.Id, Assert.Single(db.Queryable<LibraryImportBatch>().ToList()).Id);
        Assert.Equal(owner, Assert.Single(db.Queryable<AdminAuditEntry>().ToList()).ActorUserId);
        var expected = batch.Items.Select(item => item.Id).Order().ToArray();
        Assert.Equal(expected, db.Queryable<LibraryImportItem>().ToList().Select(item => item.Id).Order());
        Assert.Equal(expected, db.Queryable<MessageOutboxEntry>().ToList().Select(row => row.TaskId).Order());
        Assert.Equal(expected, bus.Messages.Select(message => message.Id).Order());
        Assert.Single(Directory.GetDirectories(Path.Combine(root, "uploads")));
        Assert.Equal(expected.Length + 1, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
    }

    private static LibraryImportController Controller(Guid actor) => new()
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", actor.ToString()), new Claim(ClaimTypes.Role, "admin")], "test"))
            }
        }
    };

    private async Task<IResult> Upload(Guid actor, string? requestKey, string audio = "audio", string lyrics = "lyrics",
        string name = "sample", Guid? songRequestId = null, bool includeSecond = false)
    {
        // Each request gets its own database connection and fresh form streams, as in separate HTTP scopes.
        using var client = database.CreateClient();
        var controller = Controller(actor);
        var context = controller.HttpContext;
        context.Request.ContentType = "multipart/form-data; boundary=test";
        if (requestKey is not null) context.Request.Headers["Idempotency-Key"] = requestKey;
        var fields = new Dictionary<string, StringValues>();
        if (songRequestId.HasValue) fields["songRequestId"] = songRequestId.Value.ToString();
        var files = new FormFileCollection { Part(name + ".flac", audio), Part(name + ".lrc", lyrics) };
        if (includeSecond) files.Add(Part("second.flac", "another"));
        context.Request.Form = new FormCollection(fields, files);
        return await controller.UploadBatch(client, staging, bus, options, Options.Create(new SongRequestFulfillmentOptions()),
            NullLogger<LibraryImportController>.Instance, default);
    }

    private static FormFile Part(string name, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "files", name);
    }

    private static int? Status(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;

    private static LibraryImportBatchDto Accepted(IResult result)
    {
        Assert.Equal(202, Status(result));
        return Assert.IsType<LibraryImportBatchDto>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
    }

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
        Directory.Delete(root, recursive: true);
    }
}
