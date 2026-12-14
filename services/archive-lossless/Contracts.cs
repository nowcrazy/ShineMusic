namespace ArchiveLossless;

/// <summary>A public Live Music Archive item and its available FLAC files.</summary>
public sealed record ArchiveItem(string Identifier, string Title, string Creator, string Source, string Lineage, ArchiveFile[] Files);

/// <summary>An original FLAC file advertised by Archive metadata.</summary>
public sealed record ArchiveFile(string FileName, string Title, long Bytes, string Md5, double? DurationSeconds);

/// <summary>A request selecting one file from public Archive metadata.</summary>
public sealed record DownloadRequest(string Identifier, string FileName);

/// <summary>A concert found in the public Live Music Archive.</summary>
public sealed record ArchiveSearchResult(string Identifier, string Title, string Creator, string Date);

/// <summary>A fully downloaded and decoded FLAC, with measurement evidence.</summary>
public sealed record DownloadResult(string Id, string Identifier, string FileName, long Bytes, string Sha256, string Md5, string Codec, int SampleRate, int Channels, int BitsPerSample, double DurationSeconds, DateTimeOffset CompletedAtUtc, string FileUrl);

/// <summary>The boundary for public Archive metadata and verified file downloads.</summary>
public interface IArchiveDownloadService
{
    Task<ArchiveSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken);
    Task<ArchiveItem> GetItemAsync(string identifier, CancellationToken cancellationToken);
    Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken);
    DownloadResult? Find(string id);
    string FilePath(string id);
}
