namespace ShineMusic.Model.Contracts;

/// <summary>已发布曲目元数据维护的只读范围。空范围会被拒绝，避免意外操作全库。</summary>
public sealed record CatalogMetadataPreviewRequest(IReadOnlyList<Guid> TrackIds);

/// <summary>单曲维护应用选择。Version 必须来自同一次预览，避免覆盖较新的编辑。</summary>
public sealed record CatalogMetadataSelection(Guid TrackId, string Version, bool RepairStatus = false);

/// <summary>应用一次元数据维护预览。</summary>
public sealed record CatalogMetadataApplyRequest(IReadOnlyList<CatalogMetadataSelection> Items);

/// <summary>回退已应用的维护操作。</summary>
public sealed record CatalogMetadataRollbackRequest(IReadOnlyList<Guid> OperationIds);

/// <summary>一项实际或预计的字段变化。</summary>
public sealed record CatalogMetadataChange(string Field, string? Before, string? After, string Source);

/// <summary>逐曲维护诊断，供管理端逐项解释和显式确认。</summary>
public sealed record CatalogMetadataRow(Guid TrackId, string Title, string Version, string Status,
    IReadOnlyList<CatalogMetadataChange> Changes, int SharedAlbumTracks, int? OriginalScore,
    int? EstimatedScore, Guid? OperationId, IReadOnlyList<string> Issues, bool CanRepairStatus);

/// <summary>一批维护操作的结果。部分曲目失败时仍返回其他曲目的诊断。</summary>
public sealed record CatalogMetadataResult(IReadOnlyList<CatalogMetadataRow> Items);
