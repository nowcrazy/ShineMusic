using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.PlaylistImport;

public sealed class YtDlpPlaylistShareTests
{
    [Theory]
    [InlineData("https://music.youtube.com/playlist?list=PL_test-123&si=share")]
    [InlineData("https://www.youtube.com/playlist?list=PL_test-123")]
    [InlineData("https://youtube.com/playlist?list=PL_test-123")]
    [InlineData("https://m.youtube.com/watch?v=video&list=PL_test-123")]
    [InlineData("https://youtu.be/video?list=PL_test-123&si=share")]
    public void Playlist_forms_are_normalized_to_the_music_playlist(string url)
    {
        var parser = new YtDlpPlaylistParser(null!);
        Assert.True(parser.CanHandle("分享播放列表：" + url + "（YouTube Music）"));
        Assert.Equal("https://music.youtube.com/playlist?list=PL_test-123", YtDlpPlaylistParser.NormalizePlaylistUrl(new Uri(url)));
    }

    [Theory]
    [InlineData("https://music.youtube.com/watch?v=video")]
    [InlineData("https://music.youtube.com.evil.test/playlist?list=PL_test")]
    [InlineData("https://music.youtube.com@evil.test/playlist?list=PL_test")]
    [InlineData("https://user:secret@music.youtube.com/playlist?list=PL_test")]
    [InlineData("https://music.youtube.com:444/playlist?list=PL_test")]
    [InlineData("https://music.youtube.com/playlist?list=first&list=second")]
    [InlineData("https://music.youtube.com/search?list=PL_test")]
    [InlineData("https://music.youtube.com/playlist?list=bad%2Fvalue")]
    public async Task Invalid_inputs_do_not_invoke_the_bridge(string input)
    {
        var parser = new YtDlpPlaylistParser(null!);
        Assert.False(parser.CanHandle(input));
        await Assert.ThrowsAsync<PlaylistParseException>(() => parser.ParseAsync(input, default));
    }

    [Fact]
    public async Task Spotify_still_returns_an_explicit_unsupported_message()
    {
        var parser = new YtDlpPlaylistParser(null!);
        var error = await Assert.ThrowsAsync<SourceUnavailableException>(() =>
            parser.ParseAsync("分享 https://open.spotify.com/playlist/abc", default));
        Assert.Contains("暂不支持", error.Message);
    }
}
