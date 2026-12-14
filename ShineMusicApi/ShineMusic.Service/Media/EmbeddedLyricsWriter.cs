using ShineMusic.Model.Entities;

namespace ShineMusic.Service;

/// <summary>Writes lyrics to an attempt-owned copy, never to an existing shared library asset.</summary>
public static class EmbeddedLyricsWriter
{
    public static void WriteCopy(string sourcePath, string destinationPath, LibraryImportItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Lyrics))
            throw new ArgumentException("Lyrics are required.", nameof(item));
        var created = false;
        try
        {
            File.Copy(sourcePath, destinationPath, overwrite: false);
            created = true;
            using (var audio = TagLib.File.Create(destinationPath))
            {
                audio.Tag.Lyrics = item.Lyrics;
                if (string.IsNullOrWhiteSpace(audio.Tag.Title) && !string.IsNullOrWhiteSpace(item.Title))
                    audio.Tag.Title = item.Title;
                if (audio.Tag.Performers.Length == 0)
                    audio.Tag.Performers = MetadataMerge.List(item.ArtistsJson);
                audio.Save();
            }
            using var readback = TagLib.File.Create(destinationPath);
            if (!string.Equals(readback.Tag.Lyrics, item.Lyrics, StringComparison.Ordinal))
                throw new IOException("The audio container did not retain the embedded lyrics.");
        }
        catch
        {
            // Only this invocation's newly created copy can be removed.
            if (created && File.Exists(destinationPath))
                File.Delete(destinationPath);
            throw;
        }
    }
}
