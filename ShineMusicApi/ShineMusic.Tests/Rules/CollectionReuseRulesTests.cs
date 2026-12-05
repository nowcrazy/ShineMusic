using ShineMusic.Model.Domain;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class CollectionReuseRulesTests
{
    [Theory]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    [InlineData("", true, false)]
    [InlineData("", false, false)]
    [InlineData("   ", false, false)]
    [InlineData("  My playlist  ", true, true)]
    public void Name_rules_distinguish_omitted_patch_fields_from_empty_names(string? name, bool required, bool valid) =>
        Assert.Equal(valid, PlaylistValidation.IsValidName(name, required));

    [Fact]
    public void Field_lengths_use_trimmed_names_and_untrimmed_descriptions()
    {
        Assert.True(PlaylistValidation.IsValidName("  " + new string('a', 100) + "  ", true));
        Assert.False(PlaylistValidation.IsValidName(new string('a', 101), false));
        Assert.True(PlaylistValidation.IsValidDescription(null));
        Assert.True(PlaylistValidation.IsValidDescription(new string('a', 500)));
        Assert.False(PlaylistValidation.IsValidDescription(new string('a', 500) + " "));
        Assert.Null(PlaylistValidation.NormalizeOptional(null));
        Assert.Null(PlaylistValidation.NormalizeOptional(" \t "));
        Assert.Equal("description", PlaylistValidation.NormalizeOptional("  description  "));
    }

    [Fact]
    public void Mapping_selects_primary_audio_direct_artwork_and_preserves_metadata()
    {
        var album = new Album { Title = "Album", ArtworkId = Guid.NewGuid() };
        var artist = new Artist { Name = "Artist" };
        var track = new Track
        {
            Title = "Song", Album = album, AlbumId = album.Id, ArtworkId = Guid.NewGuid(), ReleaseYear = 2026,
            ReleaseDate = "2026-12-05", Isrc = "USABC2600001", RegionCategory = "test",
            AlbumArtistsJson = "[\"Album Artist\"]", OriginalGenresJson = "[\"Rock\",\"bad\uFFFD\"]",
            ExtensionMetadataJson = "{\"custom\":\"value\"}",
            TrackArtists = [new TrackArtist { Artist = artist, ArtistId = artist.Id }, new TrackArtist()],
            TrackGenres = [new TrackGenre { Genre = new Genre { Name = "Rock" } },
                new TrackGenre { Genre = new Genre { Name = "Alternative" } },
                new TrackGenre { Genre = new Genre { Name = "bad\uFFFD" } }],
            MediaAssets = [new MediaAsset { Container = "flac", Codec = "flac", BitrateKbps = 900 },
                new MediaAsset { Container = "m4a", Codec = "aac", BitrateKbps = 192, IsPrimary = true }]
        };
        var dto = TrackDtoMapper.ToDto(track);
        Assert.Equal(track.Id, dto.Id);
        Assert.Equal(track.Title, dto.Title);
        Assert.Equal(artist.Id, Assert.Single(dto.Artists).Id);
        Assert.Equal(album.Id, dto.Album!.Id);
        Assert.Equal($"/api/v1/artwork/{track.ArtworkId}", dto.ArtworkUrl);
        Assert.Equal("aac", dto.Audio!.Codec);
        Assert.Equal(192, dto.Audio.BitrateKbps);
        Assert.Equal(new[] { "Alternative", "Rock" }, dto.Genres);
        Assert.Equal(new[] { "Album Artist" }, dto.AlbumArtists);
        Assert.Equal(new[] { "Rock" }, dto.OriginalGenres);
        Assert.Equal("value", dto.ExtensionMetadata!["custom"].GetString());
        Assert.Equal(track.ReleaseDate, dto.ReleaseDate);
        Assert.Equal(track.Isrc, dto.Isrc);
        Assert.Equal(track.RegionCategory, dto.RegionCategory);
        Assert.Empty(dto.MissingCoreMetadata!);
    }

    [Fact]
    public void Mapping_falls_back_to_first_audio_and_album_cover_then_preserves_absence()
    {
        var track = new Track
        {
            Title = "Song", Album = new Album { Title = "Album", ArtworkId = Guid.NewGuid() },
            MediaAssets = [new MediaAsset { Container = "flac", Codec = "flac", BitrateKbps = 900 },
                new MediaAsset { Container = "m4a", Codec = "aac", BitrateKbps = 192 }]
        };
        var dto = TrackDtoMapper.ToDto(track);
        Assert.Equal($"/api/v1/artwork/{track.Album.ArtworkId}", dto.ArtworkUrl);
        Assert.Equal("flac", dto.Audio!.Codec);
        track.Album = null;
        track.MediaAssets.Clear();
        track.AlbumArtistsJson = "invalid JSON";
        track.OriginalGenresJson = "invalid JSON";
        dto = TrackDtoMapper.ToDto(track);
        Assert.Null(dto.ArtworkUrl);
        Assert.Null(dto.Audio);
        Assert.Null(dto.Album);
        Assert.Empty(dto.AlbumArtists!);
        Assert.Empty(dto.OriginalGenres!);
        Assert.Equal(new[] { "artists", "album", "releaseYear", "artwork" }, dto.MissingCoreMetadata);
    }
}
