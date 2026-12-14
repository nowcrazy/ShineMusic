using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class UploadFileIdentityTests
{
    [Fact]
    public void Filename_fills_only_absent_fields_without_conflicting_with_tags()
    {
        var item = new LibraryImportItem { DisplayName = "刘诗诗 - 等你的季节.flac", SourceStorageKey = "uploads/uuid.flac", ContentHash = "hash" };
        MetadataMerge.ApplyFileNameFallback(item);
        Assert.Equal("等你的季节", item.Title);
        Assert.Equal(["刘诗诗"], MetadataMerge.List(item.ArtistsJson));
        Assert.All(MetadataMerge.Audit(item.MetadataAuditJson), row => Assert.Equal("filename", row.Source));

        item.Title = "标签标题";
        item.ArtistsJson = "[\"标签歌手\"]";
        MetadataMerge.ApplyFileNameFallback(item);
        Assert.Equal("标签标题", item.Title);
        Assert.Equal(["标签歌手"], MetadataMerge.List(item.ArtistsJson));
        Assert.False(MetadataMerge.HasConflicts(item));
    }

    [Fact]
    public void Filename_respects_intentionally_empty_manual_fields()
    {
        var item = new LibraryImportItem { DisplayName = "歌手 - 歌曲.flac", SourceStorageKey = "uuid.flac", ContentHash = "hash" };
        MetadataMerge.Manual(item, "title", null);
        MetadataMerge.Manual(item, "artists", Array.Empty<string>());
        MetadataMerge.ApplyFileNameFallback(item);
        Assert.Null(item.Title);
        Assert.Empty(MetadataMerge.List(item.ArtistsJson));
        Assert.False(MetadataMerge.HasConflicts(item));
    }

    [Theory]
    [InlineData("歌手 - 歌曲.flac", "歌手 - 歌曲.lrc", "歌手 - 歌曲.txt")]
    [InlineData("歌手 - 歌曲.flac", "歌手 - 歌曲.mp3", "歌手 - 歌曲.lrc")]
    public async Task Ambiguous_names_reject_batch_before_writing(string first, string second, string third)
    {
        var root = Path.Combine(Path.GetTempPath(), "shine-pairing-" + Guid.NewGuid().ToString("N"));
        var paths = new QuarantineStoragePaths(Options.Create(new StorageOptions { QuarantineRoot = root }), new EnvironmentStub(root));
        var service = new ImportStagingService(paths, Options.Create(new UploadOptions { AllowedFormats = ["flac", "mp3"] }));
        var context = new DefaultHttpContext();
        context.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
            new FormFileCollection { File(first), File(second), File(third) });
        await Assert.ThrowsAsync<LyricsPairingException>(() => service.StageAsync(context.Request, default));
        Assert.False(Directory.Exists(root) && Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any());
    }

    private static FormFile File(string name) => new(new MemoryStream(new byte[] { 1, 2, 3 }), 0, 3, "files", name);

    [Fact]
    public async Task Oversized_file_cleans_the_unfinished_write_but_keeps_other_batches()
    {
        var root = Directory.CreateTempSubdirectory("shine-upload-limit-").FullName;
        try
        {
            var paths = new QuarantineStoragePaths(Options.Create(new StorageOptions { QuarantineRoot = root }), new EnvironmentStub(root));
            var service = new ImportStagingService(paths, Options.Create(new UploadOptions
                { AllowedFormats = ["flac"], MaxFileSizeBytes = 81920 }));
            var context = new DefaultHttpContext();
            context.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
                new FormFileCollection { File("existing.flac") });
            var existing = await service.StageAsync(context.Request, default);

            var oversized = new byte[81921];
            context.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
                new FormFileCollection { File("first.flac"),
                    new FormFile(new MemoryStream(oversized), 0, oversized.Length, "files", "second.flac") });
            await Assert.ThrowsAsync<UploadLimitException>(() => service.StageAsync(context.Request, default));
            Assert.Equal(Assert.Single(existing.CreatedPaths), Assert.Single(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)));
            Assert.Single(Directory.EnumerateDirectories(Path.Combine(root, "uploads")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Matching_name_pairs_regardless_of_selection_order_and_retains_display_identity()
    {
        var root = Path.Combine(Path.GetTempPath(), "shine-pairing-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new QuarantineStoragePaths(Options.Create(new StorageOptions { QuarantineRoot = root }), new EnvironmentStub(root));
            var service = new ImportStagingService(paths, Options.Create(new UploadOptions
                { AllowedFormats = ["flac"], MaxFileSizeBytes = 1024 }));
            var context = new DefaultHttpContext();
            context.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
                new FormFileCollection { File("刘诗诗 - 等你的季节.LRC"), File("刘诗诗 - 等你的季节.flac") });
            var result = await service.StageAsync(context.Request, default);
            var audio = Assert.Single(result.Audio);
            Assert.Equal("刘诗诗 - 等你的季节.flac", audio.DisplayName);
            Assert.True(service.HasPairedLyrics(audio.StorageKey));
            Assert.Empty(result.OrphanLyrics);
            Assert.Equal(2, result.CreatedPaths.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class EnvironmentStub(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
