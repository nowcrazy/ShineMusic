using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Model.Contracts;
using ShineMusic.Service;

namespace ShineMusic.Api.Controllers;

/// <summary>只对指定的已发布曲目提供元数据预览、显式应用与安全回退。</summary>
[ApiController]
[Route("api/v1/admin/tracks/backfill-metadata")]
[Authorize(Roles = "admin")]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
public sealed class CatalogMetadataMaintenanceController(CatalogMetadataMaintenanceService service) : ControllerBase
{
    [HttpPost("preview", Name = "PreviewTrackMetadataMaintenance")]
    public async Task<IResult> Preview(CatalogMetadataPreviewRequest request, CancellationToken ct)
    {
        if (request.TrackIds is null || request.TrackIds.Count is < 1 or > 100)
            return ApiResults.ValidationError(HttpContext, "trackIds", "Select between 1 and 100 track IDs.");
        try { return Results.Ok(await service.PreviewAsync(request, ct)); }
        catch (ArgumentException) { return ApiResults.ValidationError(HttpContext, "trackIds", "Track IDs are invalid."); }
    }

    [HttpPost("apply", Name = "ApplyTrackMetadataMaintenance")]
    public async Task<IResult> Apply(CatalogMetadataApplyRequest request, CancellationToken ct)
    {
        if (!TryGetActor(out var actor)) return ApiResults.Error(HttpContext, 401, ErrorCodes.AuthenticationRequired, "An authenticated administrator is required.");
        if (request.Items is null || request.Items.Count is < 1 or > 100)
            return ApiResults.ValidationError(HttpContext, "items", "Select between 1 and 100 previewed tracks.");
        try { return Results.Ok(await service.ApplyAsync(request, actor, ct)); }
        catch (ArgumentException) { return ApiResults.ValidationError(HttpContext, "items", "Track selections are invalid."); }
    }

    [HttpPost("rollback", Name = "RollbackTrackMetadataMaintenance")]
    public async Task<IResult> Rollback(CatalogMetadataRollbackRequest request, CancellationToken ct)
    {
        if (!TryGetActor(out var actor)) return ApiResults.Error(HttpContext, 401, ErrorCodes.AuthenticationRequired, "An authenticated administrator is required.");
        if (request.OperationIds is null || request.OperationIds.Count is < 1 or > 100)
            return ApiResults.ValidationError(HttpContext, "operationIds", "Select between 1 and 100 operations.");
        try { return Results.Ok(await service.RollbackAsync(request, actor, ct)); }
        catch (ArgumentException) { return ApiResults.ValidationError(HttpContext, "operationIds", "Operation IDs are invalid."); }
    }

    private bool TryGetActor(out Guid actor) => Guid.TryParse(HttpContext.User.FindFirst("sub")?.Value, out actor);
}
