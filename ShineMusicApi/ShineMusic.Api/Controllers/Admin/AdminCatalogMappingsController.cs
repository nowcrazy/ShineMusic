using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using ShineMusic.Service.Application;

namespace ShineMusic.Api.Controllers;

/// <summary>Read, confirm and revoke provider identifiers for published tracks. Private mappings stay private.</summary>
[ApiController]
[Route("api/v1/admin/catalog-mappings")]
[Authorize(Roles = "admin")]
[Tags("Admin Catalog Mappings")]
public sealed class AdminCatalogMappingsController(AdminCatalogMappingService service) : ControllerBase
{
    [HttpGet(Name = "GetCatalogMappings")]
    [ProducesResponseType(typeof(IReadOnlyList<CatalogMappingDto>), StatusCodes.Status200OK)]
    public async Task<IResult> List(Guid? trackId, int? take, CancellationToken cancellationToken)
    {
        var limit = take ?? 100;
        if (limit is < 1 or > 500)
            return ApiResults.ValidationError(HttpContext, "take", "take must be between 1 and 500.");
        var rows = await service.ListAsync(trackId, limit, cancellationToken);
        return Results.Ok(rows.Select(ToDto).ToArray());
    }

    /// <summary>Use the actual import link. Similar titles alone are never a historical binding.</summary>
    [HttpGet("historical-candidates", Name = "GetHistoricalCatalogMappingCandidates")]
    [ProducesResponseType(typeof(IReadOnlyList<HistoricalCatalogMappingCandidateDto>), StatusCodes.Status200OK)]
    public async Task<IResult> HistoricalCandidates(int? take, CancellationToken cancellationToken)
    {
        var limit = take ?? 100;
        if (limit is < 1 or > 500)
            return ApiResults.ValidationError(HttpContext, "take", "take must be between 1 and 500.");
        var candidates = await service.HistoricalCandidatesAsync(limit, cancellationToken);
        return Results.Ok(candidates.Select(item => new HistoricalCatalogMappingCandidateDto(
                item.DownloadTaskId, item.Key.Namespace, item.Key.ExternalId, item.Key.IdentifierType,
                item.TrackId, item.SourceTitle, item.CatalogTitle))
            .ToArray());
    }

    [HttpPost("confirm", Name = "ConfirmCatalogMapping")]
    [ProducesResponseType(typeof(CatalogMappingDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IResult> Confirm(ConfirmCatalogMappingRequest request,
        CancellationToken cancellationToken)
    {
        var key = CatalogKey.Create(request.TrackIdNamespace, request.ExternalTrackId, request.IdentifierType);
        if (!request.Confirmed || key is null || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
            return ApiResults.ValidationError(HttpContext, "mapping", "A valid key, explicit confirmation and reason are required.");
        var (mapping, conflict) = await service.ConfirmAsync(key, request.TrackId, request.Reason,
            AdminAudit.Capture(HttpContext), cancellationToken);
        if (conflict)
            return ApiResults.Conflict(HttpContext, "Revoke the old mapping before correction.");
        return mapping is null ? ApiResults.NotFound(HttpContext) : Results.Ok(ToDto(mapping));
    }

    [HttpPost("{mappingId:guid}/revoke", Name = "RevokeCatalogMapping")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IResult> Revoke(Guid mappingId, RevokeCatalogMappingRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
            return ApiResults.ValidationError(HttpContext, "reason", "A revocation reason is required.");
        return await service.RevokeAsync(mappingId, request.Reason, AdminAudit.Capture(HttpContext), cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);
    }

    private static CatalogMappingDto ToDto(CatalogMapping row) => new(
        row.Id, row.TrackId, row.TrackIdNamespace, row.ExternalTrackId, row.IdentifierType,
        row.ConflictTrackId, row.IsActive, row.VerificationMethod, row.EvidenceVersion,
        row.VerifiedAtUtc, row.RevokedAtUtc, row.RevokeReason);
}

public sealed record CatalogMappingDto(Guid Id, Guid TrackId, string TrackIdNamespace, string ExternalTrackId,
    string IdentifierType, Guid? ConflictTrackId, bool IsActive, string? VerificationMethod,
    string? EvidenceVersion, DateTimeOffset? VerifiedAtUtc, DateTimeOffset? RevokedAtUtc, string? RevokeReason);

public sealed record ConfirmCatalogMappingRequest(Guid TrackId, string TrackIdNamespace,
    string ExternalTrackId, string? IdentifierType, string Reason, bool Confirmed);

public sealed record RevokeCatalogMappingRequest(string Reason);

public sealed record HistoricalCatalogMappingCandidateDto(Guid DownloadTaskId, string TrackIdNamespace,
    string ExternalTrackId, string IdentifierType, Guid CandidateTrackId, string? SourceTitle, string CatalogTitle);
