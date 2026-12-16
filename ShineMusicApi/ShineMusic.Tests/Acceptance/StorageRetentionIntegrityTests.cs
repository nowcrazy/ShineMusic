using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class StorageRetentionIntegrityTests
{
    [Fact]
    public async Task All_expired_assets_sharing_a_key_are_reclaimed_together_and_cleanup_is_idempotent()
    {
        using var fixture = new Fixture();
        var key = fixture.File();
        fixture.Asset(key);
        fixture.Asset(key);

        await fixture.Service.CleanupRetiredAsync(fixture.Db, default);
        await fixture.Service.CleanupRetiredAsync(fixture.Db, default);

        Assert.False(fixture.Exists(key));
        Assert.Empty(fixture.Db.Queryable<MediaAsset>().ToList());
    }

    [Fact]
    public async Task Protected_first_batch_does_not_starve_later_assets_with_the_same_expiry()
    {
        using var fixture = new Fixture();
        var expiry = DateTime.UtcNow.AddHours(-1);
        var protectedKeys = new List<string>();
        for (var index = 1; index <= 100; index++)
        {
            var key = fixture.File();
            fixture.Asset(key, expiry, OrderedId(index));
            fixture.Review(key);
            protectedKeys.Add(key);
        }
        var eligible = fixture.File();
        fixture.Asset(eligible, expiry, OrderedId(101));
        var later = fixture.File();
        fixture.Asset(later, expiry.AddMinutes(1), OrderedId(102));

        await fixture.Service.CleanupRetiredAsync(fixture.Db, default);

        Assert.False(fixture.Exists(eligible));
        Assert.False(fixture.Exists(later));
        Assert.Equal(100, fixture.Db.Queryable<MediaAsset>().Count());
        Assert.All(protectedKeys, key => Assert.True(fixture.Exists(key)));
    }

    [Theory]
    [InlineData("published")]
    [InlineData("primary")]
    [InlineData("unexpired")]
    [InlineData("unbounded")]
    [InlineData("artwork")]
    [InlineData("pending_review")]
    public async Task A_protected_reference_preserves_the_shared_file_and_all_expired_assets(string protection)
    {
        using var fixture = new Fixture();
        var key = fixture.File();
        var first = fixture.Asset(key);
        var second = fixture.Asset(key);
        switch (protection)
        {
            case "artwork":
                fixture.Db.Insertable(new Artwork { StorageKey = key, ContentType = "image/png" }).ExecuteCommand();
                break;
            case "pending_review":
                fixture.Review(key);
                break;
            default:
                var retained = fixture.Asset(key);
                retained.IsPublished = protection == "published";
                retained.IsPrimary = protection == "primary";
                retained.RetainUntilUtc = protection == "unbounded" ? null : DateTime.UtcNow.AddDays(1);
                fixture.Db.Updateable(retained).ExecuteCommand();
                break;
        }

        await fixture.Service.CleanupRetiredAsync(fixture.Db, default);

        Assert.True(fixture.Exists(key));
        Assert.True(fixture.Db.Queryable<MediaAsset>().Any(asset => asset.Id == first.Id));
        Assert.True(fixture.Db.Queryable<MediaAsset>().Any(asset => asset.Id == second.Id));
    }

    [Fact]
    public async Task Failed_file_deletion_rolls_back_the_whole_key_and_does_not_block_later_assets()
    {
        using var fixture = new Fixture();
        const string blockedKey = "original/a-directory.flac";
        Directory.CreateDirectory(Path.Combine(fixture.Root, blockedKey));
        var expiry = DateTime.UtcNow.AddHours(-1);
        fixture.Asset(blockedKey, expiry, OrderedId(1));
        fixture.Asset(blockedKey, expiry, OrderedId(2));
        var eligible = fixture.File();
        fixture.Asset(eligible, expiry.AddMinutes(1), OrderedId(3));

        await fixture.Service.CleanupRetiredAsync(fixture.Db, default);

        Assert.Equal(2, fixture.Db.Queryable<MediaAsset>().Where(asset => asset.StorageKey == blockedKey).Count());
        Assert.True(Directory.Exists(Path.Combine(fixture.Root, blockedKey)));
        Assert.False(fixture.Exists(eligible));
    }

    private static Guid OrderedId(int index) => Guid.Parse($"00000000-0000-0000-0000-{index:x12}");

    private sealed class Fixture : IDisposable
    {
        private readonly PostgresTestDatabase database = new();
        internal string Root { get; } = Directory.CreateTempSubdirectory("shine-retention-integrity-").FullName;
        internal SqlSugarClient Db { get; }
        internal StorageGovernanceService Service { get; }

        internal Fixture()
        {
            Db = database.CreateClient();
            Db.CodeFirst.InitTables(typeof(MediaAsset), typeof(Artwork), typeof(LibraryWorkflowReview));
            var paths = new LibraryStoragePaths(Options.Create(new StorageOptions { LibraryRoot = Root }),
                new TestEnvironment { ContentRootPath = Root });
            Service = new StorageGovernanceService(paths, NullLogger<StorageGovernanceService>.Instance);
        }

        internal MediaAsset Asset(string key, DateTime? expiry = null, Guid? id = null)
        {
            var asset = new MediaAsset
            {
                Id = id ?? Guid.NewGuid(), TrackId = Guid.NewGuid(), StorageKey = key,
                Container = "flac", Codec = "flac", ContentHash = Guid.NewGuid().ToString("N"),
                RetainUntilUtc = expiry ?? DateTime.UtcNow.AddHours(-1)
            };
            Db.Insertable(asset).ExecuteCommand();
            return asset;
        }

        internal void Review(string key) => Db.Insertable(new LibraryWorkflowReview
        {
            OwnerUserId = Guid.NewGuid(), ImportItemId = Guid.NewGuid(), OriginalStorageKey = key,
            ContentHash = Guid.NewGuid().ToString("N"), ExpiresAtUtc = DateTime.UtcNow.AddDays(1)
        }).ExecuteCommand();

        internal string File()
        {
            var key = $"original/{Guid.NewGuid():N}.flac";
            var path = Path.Combine(Root, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllBytes(path, [1, 2, 3]);
            return key;
        }

        internal bool Exists(string key) => System.IO.File.Exists(Path.Combine(Root, key));

        public void Dispose()
        {
            Db.Dispose();
            database.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}
