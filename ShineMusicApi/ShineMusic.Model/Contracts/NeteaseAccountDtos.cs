namespace ShineMusic.Model.Contracts;

public sealed record NeteaseAccountStatusDto(bool Configured, bool Authenticated,
    string? UserId, string? Nickname, string? AvatarUrl, string? Message);

public sealed record NeteaseQrLoginDto(string Key, string QrImage, string QrUrl);

public sealed record NeteaseQrLoginStatusDto(string Status, string? Message);
