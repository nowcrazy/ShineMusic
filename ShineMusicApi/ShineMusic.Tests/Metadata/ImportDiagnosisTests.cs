using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Application;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class ImportDiagnosisTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("shine-import-diagnosis-").FullName;
    private readonly QuarantineStoragePaths paths;

    public ImportDiagnosisTests() =>
        paths = new(Options.Create(new StorageOptions { QuarantineRoot = "quarantine" }), new TestEnvironment(root));

    [Fact]
    public void MissingFieldsReflectCurrentValuesAndWhetherLyricsWereRequested()
    {
        var item = NewItem();
        Assert.Equal(new[] { "title", "artists", "album", "releaseYear", "trackNumber", "discNumber", "originalGenres", "cover", "lyrics", "translatedLyrics" },
            ImportDiagnosis.MissingDiagnosisFields(item, paths, includeLyrics: true));
        Assert.Equal(new[] { "title", "artists", "album", "releaseYear", "trackNumber", "discNumber", "originalGenres", "cover" },
            ImportDiagnosis.MissingDiagnosisFields(item, paths, includeLyrics: false));

        item.Title = "Song";
        item.ArtistsJson = "[\"Singer\"]";
        item.AlbumTitle = "Release";
        item.ReleaseYear = 2020;
        item.TrackNumber = 1;
        item.DiscNumber = 1;
        item.OriginalGenresJson = "[\"Pop\"]";
        item.ArtworkStorageKey = "../outside.jpg";
        item.Lyrics = "lyrics";
        item.TranslatedLyrics = "translation";
        Assert.Equal(new[] { "cover" }, ImportDiagnosis.MissingDiagnosisFields(item, paths, includeLyrics: true));
    }

    [Theory]
    [InlineData(false, false, false, false, "identity")]
    [InlineData(true, false, false, false, "hash")]
    [InlineData(false, true, false, false, "mapping")]
    [InlineData(false, false, true, false, "ambiguous")]
    [InlineData(false, false, false, true, "identity_conflict")]
    public void DiagnosisClassifiesLocalEvidenceAndCarriesOnlyCurrentOperationData(
        bool exactHash, bool verifiedMapping, bool ambiguous, bool conflict, string expectedReason)
    {
        var item = NewItem();
        item.AutoScore = 64;
        var before = ImportDiagnosis.ImportDiagnosisSnapshot.Capture(item);
        item.AutoScore = 73;
        item.LyricsSource = "lrclib";
        item.MetadataAuditJson = JsonSerializer.Serialize(new[]
        {
            new MetadataFieldAuditDto("providerMetadataDiagnostics",
                "[{\"source\":\"netease\",\"id\":\"42\",\"reason\":\"identity_album_confirmed\",\"AlbumTitle\":\"Release\"}]",
                "provider-metadata", null, DateTime.UtcNow, false),
            new MetadataFieldAuditDto("title", "\"Song\"", "old-source", "private-provider-id", DateTime.UtcNow, false)
        });
        Guid? matchedId = conflict || ambiguous ? null : Guid.NewGuid();
        var local = new LocalCatalogResult(matchedId,
            matchedId, false, ambiguous, conflict ? "identity_conflict" : ambiguous ? "ambiguous" : "local_match",
            matchedId.HasValue ? "playable" : "unknown",
            [Guid.Parse("ac34af42-3bd7-4d16-bd09-4700952354f6")], verifiedMapping, exactHash);

        var diagnosis = ImportDiagnosis.BuildDiagnosis(before, item, local, ["album", "lyrics"], ["cover"],
            [], null, "pending_review", published: false, error: null);

        Assert.Equal(expectedReason, diagnosis.LocalReason);
        Assert.Equal(conflict || ambiguous ? "unknown" : "playable", diagnosis.AudioStatus);
        Assert.Equal(new[] { "album", "lyrics" }, diagnosis.Filled);
        Assert.Equal(new[] { "cover" }, diagnosis.Missing);
        Assert.Empty(diagnosis.Skipped);
        Assert.Equal(new[] { "lrclib", "netease" },
            diagnosis.Sources);
        Assert.Contains("netease:42 · Release", diagnosis.Candidates);
        Assert.Contains("ac34af42-3bd7-4d16-bd09-4700952354f6", diagnosis.Candidates);
        Assert.DoesNotContain(diagnosis.Sources, source => source == "old-source");
        Assert.Equal(64, diagnosis.BeforeScore);
        Assert.Equal(73, diagnosis.AfterScore);
        Assert.Equal("pending_review", diagnosis.Action);
    }

    [Fact]
    public void ItunesCandidatesAndLyricsSourcesDoNotCarryOverToNextRequest()
    {
        var item = NewItem();
        var before = ImportDiagnosis.ImportDiagnosisSnapshot.Capture(item);
        item.LyricsSource = "lrclib";
        MetadataMerge.RecordExisting(item, "itunesDiagnostics",
            new { source = "itunes", Candidates = new[] { "42 Song / Release" } }, "itunes");
        var current = ImportDiagnosis.BuildDiagnosis(before, item, null, ["lyrics"], [], [], null,
            "pending_review", false, null);
        Assert.Equal(new[] { "itunes", "lrclib" }, current.Sources);
        Assert.Equal("42 Song / Release", Assert.Single(current.Candidates));

        var next = ImportDiagnosis.BuildDiagnosis(ImportDiagnosis.ImportDiagnosisSnapshot.Capture(item),
            item, null, [], [], ["no_missing_fields"], null, "pending_review", false, null);
        Assert.Empty(next.Sources);
        Assert.Empty(next.Candidates);
        Assert.Equal("skipped", next.Action);
        Assert.Equal("no_missing_fields", Assert.Single(next.Skipped));
    }

    private static LibraryImportItem NewItem() => new()
    {
        DisplayName = "sample.mp3",
        SourceStorageKey = "quarantine/source.mp3",
        ContentHash = "hash"
    };

    public void Dispose() => Directory.Delete(root, recursive: true);

    private sealed class TestEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "ShineMusic.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
