// 职责：Media 模块共享的纯格式化 / 判定 / 脱敏函数（Application 层）。
// 这些逻辑原先在 LibraryImportJob、ImportPublishService 等上帝类里各存一份，
// 容易出现「一处改了别名映射、另一处没改」的行为漂移；现在收敛为单一事实源。
// 约束：本类不得依赖 ISqlSugarClient、IHttpClientFactory 或文件系统，便于直接单测。

using ShineMusic.Model.Contracts;
using ShineMusic.Model.Domain;

namespace ShineMusic.Service;

/// <summary>导入 / 发布流水线共用的无状态规则。</summary>
public static class ImportFormatting
{
    /// <summary>解析 JSON 字符串数组；非法 JSON 一律按空列表处理（fail-closed）。复用领域层实现。</summary>
    public static List<string> DeserializeList(string? json) => PublishGate.DeserializeList(json);

    /// <summary>按扩展名推断封面 MIME 类型；未知扩展名按二进制流处理。</summary>
    public static string GetImageContentType(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "application/octet-stream"
    };

    /// <summary>
    /// 判断 ffprobe 探测到的容器名是否匹配允许的格式列表；
    /// 处理 ffprobe 容器名与扩展名的别名映射（matroska↔mka、asf↔wma、mov/mp4↔m4a/m4b）。
    /// </summary>
    public static bool MatchesAllowedContainer(string formatNames, IReadOnlyCollection<string> allowedFormats)
    {
        var aliases = formatNames.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var allowed = new HashSet<string>(allowedFormats, StringComparer.OrdinalIgnoreCase);
        return aliases.Any(alias => allowed.Contains(alias)) ||
            (aliases.Contains("matroska", StringComparer.OrdinalIgnoreCase) && allowed.Contains("mka")) ||
            (aliases.Contains("asf", StringComparer.OrdinalIgnoreCase) && allowed.Contains("wma")) ||
            (aliases.Any(alias => alias is "mov" or "mp4") && (allowed.Contains("m4a") || allowed.Contains("m4b")));
    }

    /// <summary>把内部错误码映射为面向用户的友好消息，避免泄露内部实现细节。</summary>
    public static string SafeErrorMessage(string code) => code switch
    {
        "identity_metadata_conflict" => "Identity metadata conflicts require manual review.",
        "identity_unverified" => "歌曲身份尚未核验，请核对资料后再发布。",
        "core_metadata_missing" => "核心资料不完整，请补齐专辑、发行年或封面后再尝试自动发布。",
        "score_below_threshold" => "新版评分未达到自动发布门槛，请进行人工审核。",
        "identity_not_matched" or "existing_identity_not_matched" => "The track identity does not match the expected recording.",
        "audio_validation_failed" => "The audio failed completeness or integrity validation.",
        "preview_fragment" => "The audio is shorter than the expected complete recording.",
        "original_unavailable" => "The original audio file is no longer available.",
        "replacement_failed" => "The published audio could not be replaced. A retry may be attempted.",
        "publication_requires_review" => "Publication requires manual review.",
        "publication_transient_failure" => "Publication failed because of a temporary server error.",
        ErrorCodes.UnsupportedMediaFormat => "The file format is not supported.",
        ErrorCodes.UploadTooLarge => "The file exceeded the configured upload limit.",
        ErrorCodes.PrivateStorageQuotaExceeded => "Your retained original audio would exceed the storage quota. Remove retained files or ask an administrator to increase the quota, then retry.",
        ErrorCodes.PrivateStorageUsageUnavailable => "Your retained audio storage could not be measured. Ask an administrator to check the retained files before retrying.",
        "media_processor_unavailable" => "The server media processor is not available.",
        "media_processing_timeout" => "Media processing exceeded the configured time limit.",
        ErrorCodes.MediaParseFailed => "The media file could not be parsed.",
        ErrorCodes.MediaCorrupt => "The audio file is damaged or incomplete. Please export it again and upload the complete file.",
        ErrorCodes.TranscodeFailed => "The media file could not be transcoded.",
        ErrorCodes.ResourceNotFound => "The quarantined file could not be found.",
        _ => "The import item could not be processed."
    };
}
