namespace ShineMusic.Model.Domain;

/// <summary>用户与管理歌单共用的纯字段规则，不依赖传输或存储。</summary>
public static class PlaylistValidation
{
    public static bool IsValidName(string? name, bool required) =>
        name is null ? !required : !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 100;

    public static bool IsValidDescription(string? description) => description is null || description.Length <= 500;

    public static string? NormalizeOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
