using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Application;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;

namespace ShineMusic.Api.Controllers;

/// <summary>Administrative previews, score migration and explicit field verification.</summary>
[ApiController]
[Route("api/v1/admin/import-items")]
[Authorize(Roles = "admin")]
[Tags("Admin Import Scoring")]
public sealed class ImportScoringController : ControllerBase
{
    [HttpPost("rescore", Name = "RescoreImportItems")]
    public async Task<IResult> Rescore(RescoreImportItemsRequest request, ImportScoringService scoring,
        CancellationToken cancellationToken)
    {
        if (request.Page is < 1 or > 1_000_000 || request.PageSize is < 1 or > 500)
            return ApiResults.ValidationError(HttpContext, "paging", "Page must be positive and pageSize between 1 and 500.");
        if (request.ItemIds is not null && (request.ItemIds.Count < 1 || request.ItemIds.Count > request.PageSize
            || request.ItemIds.Any(id => id == Guid.Empty)))
            return ApiResults.ValidationError(HttpContext, "itemIds", "Select one to pageSize existing item IDs.");
        return Results.Ok(await scoring.RescoreAsync(request, cancellationToken));
    }

    [HttpPost("{itemId:guid}/verify-score", Name = "VerifyImportScore")]
    public async Task<IResult> Verify(Guid itemId, VerifyImportScoreRequest request,
        ImportScoringService scoring, IOptions<SongRequestFulfillmentOptions> fulfillment,
        CancellationToken cancellationToken)
    {
        if (request.Fields is null || request.Fields.Count is < 1 or > 8
            || request.Fields.Any(field => !ImportScoringPolicy.ReviewableFields.Contains(field, StringComparer.Ordinal))
            || request.Reason?.Length > 500)
            return ApiResults.ValidationError(HttpContext, "fields", "Select one to eight supported score fields and a reason of at most 500 characters.");
        if (!request.ExpectedUpdatedAt.HasValue)
            return ApiResults.ValidationError(HttpContext, "expectedUpdatedAt", "The displayed item's update time is required for verification.");
        if (!Guid.TryParse(User.FindFirstValue("sub"), out var reviewer))
            return Results.Unauthorized();
        var item = await scoring.FindAsync(itemId, cancellationToken);
        if (item is null) return ApiResults.NotFound(HttpContext);
        if (item.UpdatedAtUtc != request.ExpectedUpdatedAt.Value.ToUniversalTime())
            return Results.Conflict(new { message = "资料已被修改，请刷新并核对最新内容后重试。" });
        if (item.TranscodeStatus != "succeeded" || item.LeaseUntilUtc > DateTime.UtcNow)
            return Results.Conflict(new { message = "条目正在处理或尚未完成转码，请稍后核验。" });
        if (!await scoring.ConfirmAsync(item, request.Fields, reviewer, request.Reason, cancellationToken))
            return Results.Conflict(new { message = "条目已被修改，请刷新后重新核验。" });
        return Results.Ok(LibraryImportDtoMapper.ToDto(item, null, fulfillment.Value));
    }
}
