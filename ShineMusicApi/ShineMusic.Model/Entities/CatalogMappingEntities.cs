using System.Diagnostics.CodeAnalysis;
using SqlSugar;

namespace ShineMusic.Model.Entities;

/// <summary>
/// A durable, verified mapping from a provider identifier to one catalog track.
/// Provider identifiers are namespaced and the identifier type is kept separate
/// so a numeric QQ id cannot be confused with a QQ mid or another provider's id.
/// </summary>
[SugarTable("CatalogMappings")]
public sealed class CatalogMapping
{
    [SetsRequiredMembers]
    public CatalogMapping()
    {
        TrackIdNamespace = null!;
        ExternalTrackId = null!;
    }

    [SugarColumn(IsPrimaryKey = true)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TrackId { get; set; }

    [SugarColumn(Length = 80)]
    public required string TrackIdNamespace { get; set; }

    [SugarColumn(Length = 255)]
    public required string ExternalTrackId { get; set; }

    [SugarColumn(Length = 32)]
    public string IdentifierType { get; set; } = "track_id";

    /// <summary>Null means a public mapping. A value limits reuse to that owner's private track.</summary>
    [SugarColumn(IsNullable = true)]
    public Guid? OwnerUserId { get; set; }

    public bool IsActive { get; set; } = true;
    /// <summary>Conflicting evidence must never overwrite the verified target.</summary>
    [SugarColumn(IsNullable = true)]
    public Guid? ConflictTrackId { get; set; }

    [SugarColumn(Length = 40, IsNullable = true)]
    public string? VerificationMethod { get; set; }

    [SugarColumn(Length = 40, IsNullable = true)]
    public string? EvidenceVersion { get; set; }

    [SugarColumn(IsNullable = true)]
    public DateTimeOffset? VerifiedAtUtc { get; set; }

    [SugarColumn(IsNullable = true)]
    public DateTimeOffset? RevokedAtUtc { get; set; }

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? RevokeReason { get; set; }

    /// <summary>Stable title/artist/duration/media evidence used when explaining a match.</summary>
    [SugarColumn(ColumnDataType = "text", IsNullable = true)]
    public string? EvidenceJson { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
