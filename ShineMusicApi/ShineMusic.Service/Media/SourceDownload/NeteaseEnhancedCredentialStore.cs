using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;

namespace ShineMusic.Service.SourceDownload;

public interface INeteaseCredentialStore
{
    Task<string?> GetCookieAsync(CancellationToken cancellationToken = default);
    Task SaveCookieAsync(string cookie, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>单机 API/Worker 共用的加密凭据文件；每次读取磁盘，空密文载荷表示已清除。</summary>
public sealed class NeteaseEnhancedCredentialStore : INeteaseCredentialStore
{
    private const int MaxCookieBytes = 64 * 1024;
    private const string UnavailableMessage = "网易登录凭据暂时不可用，请重新登录。";
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    private readonly NeteaseEnhancedOptions _options;
    private readonly string _directory;
    private readonly string _keyDirectory;
    private readonly string _cookiePath;
    private readonly Lazy<IDataProtector> _protector;

    public NeteaseEnhancedCredentialStore(
        IOptions<SourceDownloadOptions> options,
        IHostEnvironment? environment = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value.NeteaseEnhanced;
        try
        {
            var contentRoot = Path.GetFullPath(environment?.ContentRootPath ?? Directory.GetCurrentDirectory());
            if (string.IsNullOrWhiteSpace(_options.CredentialDirectory))
                throw new SourceUnavailableException(UnavailableMessage);

            _directory = Path.GetFullPath(_options.CredentialDirectory, contentRoot);
            if (_directory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment.Equals("wwwroot", StringComparison.OrdinalIgnoreCase)))
                throw new SourceUnavailableException(UnavailableMessage);

            if (environment is IWebHostEnvironment web && !string.IsNullOrWhiteSpace(web.WebRootPath))
            {
                var relative = Path.GetRelativePath(Path.GetFullPath(web.WebRootPath, contentRoot), _directory);
                if (!Path.IsPathRooted(relative) && relative != ".."
                    && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new SourceUnavailableException(UnavailableMessage);
            }

            _keyDirectory = Path.Combine(_directory, "keys");
            _cookiePath = Path.Combine(_directory, "cookie.protected");
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            throw new SourceUnavailableException(UnavailableMessage);
        }

        // 无文件时不触发 Data Protection，避免纯构造或配置回退产生目录、密钥。
        _protector = new Lazy<IDataProtector>(() =>
        {
            EnsurePrivateDirectories();
            return DataProtectionProvider.Create(new DirectoryInfo(_keyDirectory),
                    builder => builder.SetApplicationName("ShineMusic.NeteaseEnhanced.Credentials"))
                .CreateProtector("ShineMusic.NeteaseEnhanced.Cookie.v1");
        });
    }

    public async Task<string?> GetCookieAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            FileStream stream;
            try
            {
                stream = new FileStream(_cookiePath, new FileStreamOptions
                {
                    Mode = System.IO.FileMode.Open,
                    Access = FileAccess.Read,
                    // Windows 读取期间也允许写入者原子替换旧文件。
                    Share = FileShare.Read | FileShare.Delete,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                });
            }
            catch (FileNotFoundException)
            {
                return _options.Cookie;
            }
            catch (DirectoryNotFoundException)
            {
                return _options.Cookie;
            }

            byte[] encrypted;
            await using (stream)
            {
                if (stream.Length is <= 0 or > MaxCookieBytes + 4096)
                    throw new SourceUnavailableException(UnavailableMessage);
                encrypted = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(encrypted.AsMemory(), cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var plaintext = _protector.Value.Unprotect(encrypted);
            try
            {
                RestrictKeyFilePermissions();
                cancellationToken.ThrowIfCancellationRequested();
                if (plaintext.Length > MaxCookieBytes)
                    throw new SourceUnavailableException(UnavailableMessage);
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            // 不附带底层异常；其中可能含有磁盘路径或密钥细节。
            throw new SourceUnavailableException(UnavailableMessage);
        }
    }

    public Task SaveCookieAsync(string cookie, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(cookie))
            throw new ArgumentException("网易 Cookie 不能为空。", nameof(cookie));
        if (cookie.Length > MaxCookieBytes || Encoding.UTF8.GetByteCount(cookie) > MaxCookieBytes)
            throw new ArgumentException("网易 Cookie 超出允许长度。", nameof(cookie));
        return WriteCookieAsync(cookie, cancellationToken);
    }

    // 持久化加密空字符串作为 tombstone，不能删除文件后恢复到配置/环境变量 Cookie。
    public Task ClearAsync(CancellationToken cancellationToken = default) =>
        WriteCookieAsync(string.Empty, cancellationToken);

    private async Task WriteCookieAsync(string cookie, CancellationToken cancellationToken)
    {
        await WriteGate.WaitAsync(cancellationToken);
        string? temporaryPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsurePrivateDirectories();
            var plaintext = Encoding.UTF8.GetBytes(cookie);
            byte[] encrypted;
            try
            {
                encrypted = _protector.Value.Protect(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
            RestrictKeyFilePermissions();
            cancellationToken.ThrowIfCancellationRequested();

            temporaryPath = Path.Combine(_directory, $".cookie.{Guid.NewGuid():N}.tmp");
            var fileOptions = new FileStreamOptions
            {
                Mode = System.IO.FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = FileMode;

            await using (var stream = new FileStream(temporaryPath, fileOptions))
            {
                // 临时文件也只包含密文；取消或失败均在 finally 中清理。
                await stream.WriteAsync(encrypted.AsMemory(), cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, _cookiePath, overwrite: true);
            temporaryPath = null;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            throw new SourceUnavailableException(UnavailableMessage);
        }
        finally
        {
            try
            {
                if (temporaryPath is not null)
                    File.Delete(temporaryPath);
            }
            catch (Exception exception) when (IsStorageFailure(exception))
            {
                // 清理失败不得用含路径的异常覆盖原始错误/取消；文件内也没有明文。
            }
            WriteGate.Release();
        }
    }

    private void EnsurePrivateDirectories()
    {
        // Windows 保留部署目录继承的 ACL，不访问个人用户的默认密钥目录。
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_directory);
            Directory.CreateDirectory(_keyDirectory);
            return;
        }

        Directory.CreateDirectory(_directory, DirectoryMode);
        File.SetUnixFileMode(_directory, DirectoryMode);
        Directory.CreateDirectory(_keyDirectory, DirectoryMode);
        File.SetUnixFileMode(_keyDirectory, DirectoryMode);
    }

    private void RestrictKeyFilePermissions()
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var keyFile in Directory.EnumerateFiles(_keyDirectory, "*.xml"))
            File.SetUnixFileMode(keyFile, FileMode);
    }

    private static bool IsStorageFailure(Exception exception) => exception is
        IOException or UnauthorizedAccessException or SecurityException or CryptographicException
        or InvalidOperationException or ArgumentException or NotSupportedException or FormatException or System.Xml.XmlException;
}
