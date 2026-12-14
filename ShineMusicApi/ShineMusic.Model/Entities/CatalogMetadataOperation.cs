using SqlSugar;

namespace ShineMusic.Model.Entities;

/// <summary>已发布曲目维护的逐曲操作记录，保留回退快照和实际改动。</summary>
[SugarTable("CatalogMetadataOperations")]
public sealed class CatalogMetadataOperation
{
    [SugarColumn(IsPrimaryKey = true)]
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TrackId { get; set; }
    public Guid ActorUserId { get; set; }
    public string Version { get; set; } = "";
    public string Status { get; set; } = "applied";
    [SugarColumn(ColumnDataType = "text")]
    public string OriginalSnapshotJson { get; set; } = "";
    [SugarColumn(ColumnDataType = "text")]
    public string AppliedChangesJson { get; set; } = "";
    [SugarColumn(ColumnDataType = "timestamptz")]
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    [SugarColumn(IsNullable = true)]
    public Guid? RolledBackBy { get; set; }
    [SugarColumn(IsNullable = true, ColumnDataType = "timestamptz")]
    public DateTime? RolledBackAtUtc { get; set; }
}
