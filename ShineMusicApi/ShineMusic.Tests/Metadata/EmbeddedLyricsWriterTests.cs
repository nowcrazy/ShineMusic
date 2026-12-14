using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class EmbeddedLyricsWriterTests : IDisposable
{
    private const string Lyrics = "[ar:刘诗诗]\n[ti:等你的季节]\n[00:00.00]等夏天等秋天\n[00:00.50]等下个季节";
    private readonly string root = Directory.CreateTempSubdirectory("shine-embedded-lyrics-").FullName;

    [Theory]
    [InlineData("flac", "flac")]
    [InlineData("mp3", "libmp3lame")]
    [InlineData("m4a", "aac")]
    [Trait("Category", "FfmpegIntegration")]
    public async Task WritesTimedChineseLyricsWithoutChangingAudioFramesOrSource(string extension, string codec)
    {
        var source = Path.Combine(root, "source." + extension);
        var destination = Path.Combine(root, "embedded." + extension);
        await GenerateAsync(source, codec);
        var sourceBytes = await File.ReadAllBytesAsync(source);
        var originalPcm = await DecodeHashAsync(source);

        EmbeddedLyricsWriter.WriteCopy(source, destination, Item());

        using var readback = TagLib.File.Create(destination);
        Assert.Equal(Lyrics, readback.Tag.Lyrics);
        Assert.Equal("等你的季节", readback.Tag.Title);
        Assert.Equal(new[] { "刘诗诗" }, readback.Tag.Performers);
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source));
        Assert.Equal(originalPcm, await DecodeHashAsync(destination));
    }

    [Theory]
    [InlineData("flac", "flac")]
    [InlineData("mp3", "libmp3lame")]
    [InlineData("m4a", "aac")]
    [Trait("Category", "FfmpegIntegration")]
    public async Task KeepsExistingTitleAndArtistsWhenEmbedding(string extension, string codec)
    {
        var source = Path.Combine(root, "tagged." + extension);
        var destination = Path.Combine(root, "embedded." + extension);
        await GenerateAsync(source, codec);
        using (var original = TagLib.File.Create(source))
        {
            original.Tag.Title = "Existing title";
            original.Tag.Performers = ["Existing artist"];
            original.Save();
        }

        EmbeddedLyricsWriter.WriteCopy(source, destination, Item());

        using var readback = TagLib.File.Create(destination);
        Assert.Equal("Existing title", readback.Tag.Title);
        Assert.Equal(new[] { "Existing artist" }, readback.Tag.Performers);
        Assert.Equal(Lyrics, readback.Tag.Lyrics);
    }

    [Fact]
    public async Task ExistingDestinationIsNeitherOverwrittenNorDeleted()
    {
        var source = Path.Combine(root, "source.flac");
        var destination = Path.Combine(root, "existing.flac");
        await File.WriteAllTextAsync(source, "source bytes");
        await File.WriteAllTextAsync(destination, "existing destination bytes");

        Assert.Throws<IOException>(() => EmbeddedLyricsWriter.WriteCopy(source, destination, Item()));

        Assert.Equal("existing destination bytes", await File.ReadAllTextAsync(destination));
        Assert.Equal("source bytes", await File.ReadAllTextAsync(source));
    }

    [Fact]
    public async Task InvalidAudioRemovesOnlyItsFailedCopy()
    {
        var source = Path.Combine(root, "invalid.flac");
        var destination = Path.Combine(root, "failed.flac");
        await File.WriteAllTextAsync(source, "invalid audio");

        Assert.ThrowsAny<Exception>(() => EmbeddedLyricsWriter.WriteCopy(source, destination, Item()));

        Assert.False(File.Exists(destination));
        Assert.Equal("invalid audio", await File.ReadAllTextAsync(source));
    }

    private static LibraryImportItem Item() => new()
    {
        Lyrics = Lyrics,
        Title = "等你的季节",
        ArtistsJson = JsonSerializer.Serialize(new[] { "刘诗诗" })
    };

    private static async Task GenerateAsync(string path, string codec) => await RunFfmpegAsync(
        "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:a", codec, path);

    private static async Task<byte[]> DecodeHashAsync(string path)
    {
        var bytes = await RunFfmpegAsync("-i", path, "-map", "0:a:0", "-f", "s16le", "-c:a", "pcm_s16le", "pipe:1");
        return SHA256.HashData(bytes);
    }

    private static async Task<byte[]> RunFfmpegAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo(TestFfmpeg.Options().ExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var argument in new[] { "-nostdin", "-hide_banner", "-v", "error" }.Concat(arguments))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.BaseStream.CopyToAsync(output);
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errorTask);
        return output.ToArray();
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
