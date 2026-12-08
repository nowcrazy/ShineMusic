namespace ShineMusic.Service.SourceProviders.Abstractions;

/// <summary>统一模型中的元数据字段。</summary>
public enum ProviderMetadataField
{
    /// <summary>平台标识。</summary>
    ProviderName,
    /// <summary>平台曲目或视频 ID。</summary>
    ProviderTrackId,
    /// <summary>标题。</summary>
    Title,
    /// <summary>艺人或平台作者。</summary>
    Artists,
    /// <summary>专辑或歌单名。</summary>
    AlbumTitle,
    /// <summary>时长（毫秒）。</summary>
    DurationMs,
    /// <summary>发行或视频发布年份。</summary>
    ReleaseYear,
    /// <summary>流派。</summary>
    Genres,
    /// <summary>封面链接。</summary>
    CoverUrl,
    /// <summary>来源页面链接。</summary>
    SourcePageUrl,
    /// <summary>许可或平台收费说明。</summary>
    License,
    /// <summary>声明音质，非探测结果。</summary>
    Quality,
    /// <summary>声明无损可用标记，非探测结果。</summary>
    IsLosslessAvailable,
}

/// <summary>单个入口的字段来源；Supported 仅表示实现会映射，单曲仍可能缺值。</summary>
public sealed record MetadataFieldSource(bool Supported, string Source, string Meaning);

/// <summary>搜索与详情分别声明字段，不将搜索结果的丰富度当成详情保证。</summary>
public sealed record ProviderMetadataFieldDescriptor(
    ProviderMetadataField Field, MetadataFieldSource Search, MetadataFieldSource Detail);

/// <summary>独立的静态字段目录；不探测网络、文件或真实音质。</summary>
public static class ProviderMetadataCatalog
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<ProviderMetadataFieldDescriptor>> Entries =
        new Dictionary<string, IReadOnlyList<ProviderMetadataFieldDescriptor>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>已登记的平台名称。</summary>
    public static IEnumerable<string> ProviderNames => Entries.Keys;

    /// <summary>按平台标识查找字段；忽略大小写，未知平台返回空列表。</summary>
    public static IReadOnlyList<ProviderMetadataFieldDescriptor> GetFields(string providerName) =>
        Entries.TryGetValue(providerName, out var fields) ? fields : Array.Empty<ProviderMetadataFieldDescriptor>();

}
