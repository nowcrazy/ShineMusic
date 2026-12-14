namespace ShineMusic.Service.Media;

/// <summary>Encodes one bounded artwork rendition. Paths are supplied by the trusted storage service.</summary>
public interface IArtworkRenditionEncoder
{
    Task EncodeAsync(string source, string destination, int size, CancellationToken cancellationToken);
}
