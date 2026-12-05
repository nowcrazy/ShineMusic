using ShineMusic.Model.Contracts;

namespace ShineMusic.Service.SourceDownload;

/// <summary>Only fixed codes and counts are persisted; never resolver URLs, headers or response bodies.</summary>
internal sealed record DownloadAttemptDiagnostics(
    int ResolvedCandidates = 0,
    int QualityFilteredCandidates = 0,
    int DownloadAttempts = 0,
    int AudioRejectedCandidates = 0,
    int ResolutionErrors = 0,
    int DownloadErrors = 0,
    IReadOnlyList<TaskResolutionDiagnosticDto>? Resolution = null);

internal sealed class SourceCandidateUnavailableException(
    string reasonCode, string stage, string message) : Exception(message)
{
    public string ReasonCode { get; } = reasonCode;
    public string Stage { get; } = stage;
}

internal static class SourceDownloadDiagnostics
{
    internal static SourceCandidateUnavailableException Exhausted(
        DownloadAttemptDiagnostics diagnostics, string? rejectionReason, string? rejectionCode)
    {
        if (diagnostics.AudioRejectedCandidates > 0)
            return new(rejectionCode ?? "audio_validation_rejected", "audio_validation",
                rejectionReason ?? "下载文件未通过音频校验。");
        if (diagnostics.QualityFilteredCandidates > 0)
            return new("quality_policy_filtered", "candidate_filter", "解析到的候选均未达到配置的音质门槛。");
        return new("resolution_no_candidates", "resolve", "音源解析未返回下载候选，具体原因未知。");
    }
}
