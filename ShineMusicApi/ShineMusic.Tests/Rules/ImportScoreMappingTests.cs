using System.Text.Json;
using ShineMusic.Api.Application;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class ImportScoreMappingTests
{
    [Fact]
    public void Historical_six_dimension_scores_keep_their_breakdown_and_are_marked_old()
    {
        const string json = """
            {"Total":100,"Title":{"Score":25,"MaxScore":25,"Reason":"available"},
             "Artists":{"Score":20,"MaxScore":20,"Reason":"available"},
             "Album":{"Score":15,"MaxScore":15,"Reason":"available"},
             "Duration":{"Score":15,"MaxScore":15,"Reason":"available"},
             "Region":{"Score":5,"MaxScore":5,"Reason":"available"},
             "Lyrics":{"Score":20,"MaxScore":20,"Reason":"available"}}
            """;

        var dto = Assert.IsType<ShineMusic.Model.Contracts.ImportScoreBreakdownDto>(LibraryImportDtoMapper.ParseBreakdown(json));

        Assert.Equal(100, dto.Total);
        Assert.Equal(25, dto.Title.Score);
        Assert.Equal(1, dto.PolicyVersion);
        Assert.False(dto.IsCurrent);
        Assert.Null(dto.ReleaseYear);
        Assert.Null(dto.Artwork);
        Assert.Equal("unverified", dto.AudioCheck?.Status);
    }

    [Fact]
    public void Current_eight_dimension_score_becomes_stale_after_metadata_edit()
    {
        var item = Item();
        var score = SourceScoreCalculator.Calculate(item);
        item.AutoScore = score.Total;
        item.AutoScoreBreakdownJson = score.ToBreakdownJson();

        var current = LibraryImportDtoMapper.ToDto(item, null, new SongRequestFulfillmentOptions());

        Assert.True(current.ScoreBreakdown?.IsCurrent);
        Assert.Equal(2, current.ScoreBreakdown?.PolicyVersion);
        Assert.NotNull(current.ScoreBreakdown?.ReleaseYear);
        Assert.NotNull(current.ScoreBreakdown?.Artwork);
        Assert.Equal("unverified", current.ScoreBreakdown?.Title.Status);
        item.Title = "Different title";
        Assert.False(LibraryImportDtoMapper.ToDto(item, null, new SongRequestFulfillmentOptions()).ScoreBreakdown?.IsCurrent);
    }

    [Fact]
    public void Machine_match_reasons_remain_distinct_from_explicit_administrator_review()
    {
        var item = Item();
        var identity = new TrackIdentity(item.Title!, ["Ella Mai"], item.DurationMs, item.AlbumTitle);
        MetadataMerge.RecordExisting(item, "title", item.Title, "embedded");
        MetadataMerge.RecordExisting(item, "artists", identity.Artists, "embedded");
        MetadataMerge.RecordExisting(item, "album", item.AlbumTitle, "embedded");
        MetadataMerge.RecordExisting(item, "durationMs", item.DurationMs, "ffprobe");
        Assert.True(ImportScoringPolicy.RecordMachineEvidence(item, identity,
            identity with { DurationMs = item.DurationMs + 250 }, "itunes", "123"));
        ImportScoringPolicy.Apply(item, ImportScoringPolicy.Evaluate(item, null, null));

        var breakdown = LibraryImportDtoMapper.ToDto(item, null, new SongRequestFulfillmentOptions()).ScoreBreakdown!;

        Assert.Equal("matched", breakdown.VerificationStatus);
        Assert.Contains("独立元数据证据", breakdown.Title.Reason);
        Assert.DoesNotContain("管理员", breakdown.Title.Reason);
        Assert.Contains("实际音频探测", breakdown.Duration.Reason);
    }

    [Fact]
    public void Audio_diagnostics_only_expose_controlled_messages_and_hide_storage_and_exception_data()
    {
        var item = Item();
        var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(SourceScoreCalculator.Calculate(item).ToBreakdownJson())!;
        json["verification"] = JsonSerializer.SerializeToElement(new
        {
            accepted = false, reason = "delivery_contract_mismatch", primaryStorageKey = "private/original.mp3",
            exception = @"C:\secret\original.mp3", failures = new[] { "primary_asset_missing: private/original.mp3", @"exception C:\secret\original.mp3" },
            warnings = new[] { "bitrate_unknown", "unknown_private_message" }
        });
        item.AutoScoreBreakdownJson = JsonSerializer.Serialize(json);

        var dto = LibraryImportDtoMapper.ToDto(item, null, new SongRequestFulfillmentOptions());
        var audio = Assert.IsType<ShineMusic.Model.Contracts.ImportAudioCheckDto>(dto.ScoreBreakdown?.AudioCheck);
        Assert.Equal("failed", audio.Status);
        Assert.Equal("delivery_contract_mismatch", audio.Reason);
        Assert.Contains("播放文件缺失。", audio.Messages);
        Assert.Contains("音频码率尚未验证。", audio.Messages);
        var serialized = JsonSerializer.Serialize(dto);
        Assert.DoesNotContain("private/", serialized);
        Assert.DoesNotContain("secret", serialized);
        Assert.DoesNotContain("unknown_private_message", serialized);
        Assert.DoesNotContain("inputFingerprint", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{\"total\":100}")]
    public void Invalid_or_incomplete_breakdowns_do_not_claim_a_current_score(string json)
    {
        Assert.Null(LibraryImportDtoMapper.ParseBreakdown(json));
    }

    private static LibraryImportItem Item() => new()
    {
        DisplayName = "100.mp3", SourceStorageKey = "100.mp3", ContentHash = "hash", Title = "100",
        ArtistsJson = "[\"Ella Mai\"]", AlbumTitle = "100", DurationMs = 234000, ReleaseYear = 2026,
        ArtworkStorageKey = "artwork/100.jpg", RegionCategory = "欧美", Lyrics = "Words", LyricsConfidence = 1
    };
}
