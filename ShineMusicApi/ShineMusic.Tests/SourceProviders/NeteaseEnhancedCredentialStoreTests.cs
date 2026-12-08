using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class NeteaseEnhancedCredentialStoreTests : IDisposable
{
    private const string Cookie = "MUSIC_U=offline-test-secret; __csrf=offline-test-csrf";
    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), "ShineMusic.Tests",
        $"netease-credentials-{Guid.NewGuid():N}");

    private string CredentialDirectory => Path.Combine(_contentRoot, "credentials");
    private string CookiePath => Path.Combine(CredentialDirectory, "cookie.protected");

    public NeteaseEnhancedCredentialStoreTests() => Directory.CreateDirectory(_contentRoot);

    [Fact]
    public async Task Save_encrypts_cookie_and_persists_shared_keys_beside_it()
    {
        var store = Create();

        await store.SaveCookieAsync(Cookie);

        Assert.True(File.Exists(CookiePath));
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(CredentialDirectory, "keys"), "*.xml"));
        await AssertNoPlaintextAsync(Cookie);
        Assert.Equal(Cookie, await store.GetCookieAsync());
        Assert.Empty(Directory.EnumerateFiles(CredentialDirectory, "*.tmp"));
    }

    [Fact]
    public async Task Other_instance_reads_saved_cookie_and_subsequent_replacements_without_caching()
    {
        var writer = Create();
        var reader = Create("MUSIC_U=configured-fallback");
        Assert.Equal("MUSIC_U=configured-fallback", await reader.GetCookieAsync());

        await writer.SaveCookieAsync(Cookie);
        Assert.Equal(Cookie, await reader.GetCookieAsync());
        Assert.Equal(Cookie, await Create().GetCookieAsync());

        const string replacement = "MUSIC_U=another-offline-test-account";
        await writer.SaveCookieAsync(replacement);
        Assert.Equal(replacement, await reader.GetCookieAsync());
        Assert.Equal(replacement, await Create().GetCookieAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clear_persists_tombstone_over_configured_cookie(bool previouslySaved)
    {
        var store = Create("MUSIC_U=configured-fallback");
        var reader = Create("MUSIC_U=another-configured-fallback");
        if (previouslySaved)
        {
            await store.SaveCookieAsync(Cookie);
            Assert.Equal(Cookie, await reader.GetCookieAsync());
        }

        await store.ClearAsync();

        Assert.True(File.Exists(CookiePath));
        Assert.Equal(string.Empty, await store.GetCookieAsync());
        Assert.Equal(string.Empty, await reader.GetCookieAsync());
        Assert.Equal(string.Empty, await Create("MUSIC_U=new-configured-fallback").GetCookieAsync());
        await AssertNoPlaintextAsync(Cookie);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corruption_fails_safely_without_fallback_and_clear_can_replace_it(bool tamperCiphertext)
    {
        var store = Create("MUSIC_U=configured-fallback");
        await store.SaveCookieAsync(Cookie);
        if (tamperCiphertext)
        {
            var bytes = await File.ReadAllBytesAsync(CookiePath);
            bytes[^1] ^= 0xff;
            await File.WriteAllBytesAsync(CookiePath, bytes);
        }
        else
        {
            await File.WriteAllTextAsync(CookiePath, Cookie + _contentRoot);
        }

        var exception = await Assert.ThrowsAsync<SourceUnavailableException>(() => store.GetCookieAsync());

        Assert.Equal("网易登录凭据暂时不可用，请重新登录。", exception.Message);
        Assert.DoesNotContain(Cookie, exception.ToString());
        Assert.DoesNotContain(_contentRoot, exception.ToString());
        Assert.Null(exception.InnerException);
        await store.ClearAsync();
        Assert.Equal(string.Empty, await Create("MUSIC_U=configured-fallback").GetCookieAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Canceled_save_and_clear_leave_no_temporary_plaintext_or_changed_cookie(bool previouslySaved)
    {
        const string previousCookie = "MUSIC_U=previous-offline-test-account";
        const string fallback = "MUSIC_U=configured-fallback";
        var store = Create(fallback);
        if (previouslySaved) await store.SaveCookieAsync(previousCookie);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveCookieAsync(Cookie, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ClearAsync(cancellation.Token));

        Assert.Equal(previouslySaved ? previousCookie : fallback, await store.GetCookieAsync());
        if (Directory.Exists(CredentialDirectory))
        {
            Assert.Empty(Directory.EnumerateFiles(CredentialDirectory, "*.tmp"));
            await AssertNoPlaintextAsync(Cookie);
        }
        else
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(_contentRoot));
        }
    }

    [Fact]
    public async Task Failed_atomic_replace_removes_encrypted_temporary_file()
    {
        var store = Create();
        Directory.CreateDirectory(CookiePath);

        var exception = await Assert.ThrowsAsync<SourceUnavailableException>(() => store.SaveCookieAsync(Cookie));

        Assert.DoesNotContain(Cookie, exception.ToString());
        Assert.DoesNotContain(_contentRoot, exception.ToString());
        Assert.Null(exception.InnerException);
        Assert.Empty(Directory.EnumerateFiles(CredentialDirectory, "*.tmp"));
        await AssertNoPlaintextAsync(Cookie);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_file_falls_back_to_options_without_creating_files(bool withEnvironment)
    {
        var options = CreateOptions(Cookie, withEnvironment ? "credentials" : CredentialDirectory);
        var store = new NeteaseEnhancedCredentialStore(options,
            withEnvironment ? new TestEnvironment(_contentRoot) : null);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_contentRoot));

        Assert.Equal(Cookie, await store.GetCookieAsync());
        Assert.Equal(Cookie, await store.GetCookieAsync());

        Assert.False(Directory.Exists(CredentialDirectory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_contentRoot));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    public async Task Save_rejects_empty_cookie_without_creating_files(string? cookie)
    {
        var store = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveCookieAsync(cookie!));

        Assert.Empty(Directory.EnumerateFileSystemEntries(_contentRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_rejects_cookie_over_64_kib_in_utf8(bool multibyte)
    {
        var store = Create();
        var cookie = multibyte ? new string('密', 64 * 1024 / 3 + 1) : new string('x', 64 * 1024 + 1);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => store.SaveCookieAsync(cookie));

        Assert.DoesNotContain(cookie, exception.ToString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_contentRoot));
    }

    [Fact]
    public async Task Save_accepts_exactly_64_kib()
    {
        var store = Create();
        var cookie = new string('x', 64 * 1024);

        await store.SaveCookieAsync(cookie);

        Assert.Equal(cookie, await Create().GetCookieAsync());
    }

    [Theory]
    [InlineData("wwwroot")]
    [InlineData("wwwroot/credentials")]
    [InlineData("custom-public/credentials")]
    public void Credential_directory_cannot_be_inside_web_root(string directory)
    {
        var environment = new TestEnvironment(_contentRoot)
        {
            WebRootPath = Path.Combine(_contentRoot, "custom-public"),
        };

        var exception = Assert.Throws<SourceUnavailableException>(() =>
            new NeteaseEnhancedCredentialStore(CreateOptions(Cookie, directory), environment));

        Assert.DoesNotContain(_contentRoot, exception.ToString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_contentRoot));
    }

    [Fact]
    public async Task Unix_directories_and_files_have_owner_only_permissions()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Create();

        await store.SaveCookieAsync(Cookie);

        var directoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(directoryMode, File.GetUnixFileMode(CredentialDirectory));
        Assert.Equal(directoryMode, File.GetUnixFileMode(Path.Combine(CredentialDirectory, "keys")));
        foreach (var path in Directory.EnumerateFiles(CredentialDirectory, "*", SearchOption.AllDirectories))
            Assert.Equal(fileMode, File.GetUnixFileMode(path));
    }

    private NeteaseEnhancedCredentialStore Create(string cookie = "") =>
        new(CreateOptions(cookie, "credentials"), new TestEnvironment(_contentRoot));

    private static IOptions<SourceDownloadOptions> CreateOptions(string cookie, string directory) =>
        Options.Create(new SourceDownloadOptions
        {
            NeteaseEnhanced = new NeteaseEnhancedOptions
            {
                Cookie = cookie,
                CredentialDirectory = directory,
            },
        });

    private async Task AssertNoPlaintextAsync(string cookie)
    {
        foreach (var path in Directory.EnumerateFiles(CredentialDirectory, "*", SearchOption.AllDirectories))
        {
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.DoesNotContain(cookie, Encoding.UTF8.GetString(bytes));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_contentRoot)) Directory.Delete(_contentRoot, recursive: true);
    }

    private sealed class TestEnvironment(string contentRoot) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = nameof(NeteaseEnhancedCredentialStoreTests);
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.Combine(contentRoot, "wwwroot");
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
