using SqlSugar;

namespace ShineMusic.Model.Entities;

/// <summary>
/// A committed admin upload. The composite primary key serializes attempts for one actor.
/// The referenced library_import_batches row owns the live processing status. The binding
/// is permanent, so an archived batch cannot accidentally be recreated by a late retry.
/// </summary>
[SugarTable("LibraryUploadReceipts")]
public sealed class LibraryUploadReceipt
{
    [SugarColumn(IsPrimaryKey = true)]
    public Guid OwnerId { get; set; }

    [SugarColumn(IsPrimaryKey = true)]
    public Guid RequestKey { get; set; }

    [SugarColumn(Length = 64)]
    public string Fingerprint { get; set; } = string.Empty;

    public Guid BatchId { get; set; }

    [SugarColumn(ColumnDataType = "timestamptz")]
    public DateTime CreatedAtUtc { get; set; }
}
