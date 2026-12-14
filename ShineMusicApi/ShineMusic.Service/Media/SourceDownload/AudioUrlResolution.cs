namespace ShineMusic.Service.SourceDownload;

/// <summary>不含地址、响应正文或凭据的解析诊断。</summary>
public sealed record AudioUrlResolveDiagnostic(string Stage, string Code, int? HttpStatus = null,
    int? CandidateCount = null, string? ResolverId = null);
