namespace JamendoLossless;
/// <summary>Official track metadata and its artist-specified license.</summary>
public sealed record JamendoTrack(long Id, string Title, long ArtistId, string Artist, string Album, double DurationSeconds, bool Available, bool Downloadable, string LicenseUrl, string[] LicenseTerms);
/// <summary>A track selected by numeric official Jamendo ID.</summary>
public sealed record DownloadRequest(long TrackId);
/// <summary>A fully downloaded and decoded FLAC with evidence; no upstream checksum is available.</summary>
public sealed record DownloadResult(string Id, JamendoTrack Track, long Bytes, string Sha256, string Codec, int SampleRate, int Channels, int BitsPerSample, double DurationSeconds, DateTimeOffset CompletedAtUtc, string FileUrl);
/// <summary>Official Jamendo metadata and verified lossless download operations.</summary>
public interface IJamendoService
{
    Task<JamendoTrack[]> SearchAsync(string query, int limit, CancellationToken token);
    Task<JamendoTrack> GetTrackAsync(long trackId, CancellationToken token);
    Task<DownloadResult> DownloadAsync(long trackId, CancellationToken token);
    DownloadResult? Find(string id);
    string FilePath(string id);
}
