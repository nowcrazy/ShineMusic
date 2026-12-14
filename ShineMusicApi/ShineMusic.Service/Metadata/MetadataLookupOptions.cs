namespace ShineMusic.Service;

/// <summary>Limits for one import item, shared by search, detail, lyrics and artwork.</summary>
public sealed class MetadataLookupOptions
{
    public const string SectionName = "MetadataLookup";
    public int TimeoutSeconds { get; set; } = 30;
    public bool ProvidersEnabled { get; set; } = true;
    public bool ItunesEnabled { get; set; } = true;
    public bool ArtworkEnabled { get; set; } = true;
    public string ItunesPrimaryMarket { get; set; } = "TW";
    public string? ItunesFallbackMarket { get; set; }
    public int ProviderIntervalMilliseconds { get; set; } = 250;
    public int ItunesIntervalMilliseconds { get; set; } = 3000;
}
