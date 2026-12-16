using System.Diagnostics;
using System.Security.Cryptography;

namespace JamendoLossless;

internal static class FlacIntegrityValidator
{
    public static async Task ValidateCompleteAsync(string ffmpeg, string path, int sampleRate, int channels, int bitsPerSample, CancellationToken token)
    {
        // ffprobe reports STREAMINFO's promised duration, and a clean frame-boundary EOF
        // can give ffmpeg exit code 0. Check the actual decoded PCM against that promise.
        var integrity = await ReadIntegrityAsync(path, sampleRate, channels, bitsPerSample, token);
        var format = bitsPerSample == 8 ? "s8" : $"s{bitsPerSample}le";
        var settings = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-nostdin", "-hide_banner", "-v", "error", "-xerror", "-i", path,
                     "-map", "0:a:0", "-vn", "-c:a", "pcm_" + format, "-f", format, "-" })
            settings.ArgumentList.Add(argument);
        using var process = Process.Start(settings) ?? throw new InvalidOperationException();
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var buffer = new byte[81920];
            long bytes = 0;
            int read;
            while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, token)) > 0)
            {
                bytes += read;
                if (bytes > integrity.SampleBytes) throw new InvalidDataException();
                hash.AppendData(buffer, 0, read);
            }
            await process.WaitForExitAsync(token);
            await errors;
            if (process.ExitCode != 0 || bytes != integrity.SampleBytes ||
                integrity.Md5 is { } md5 && !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), md5))
                throw new InvalidDataException();
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync(CancellationToken.None);
            try { await errors; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            throw;
        }
    }

    private sealed record Integrity(long SampleBytes, byte[]? Md5);

    private static async Task<Integrity> ReadIntegrityAsync(string path, int sampleRate, int channels, int bitsPerSample, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var header = new byte[42];
        if (await input.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, token) != header.Length ||
            !header.AsSpan(0, 4).SequenceEqual("fLaC"u8) || (header[4] & 0x7f) != 0 ||
            header[5] != 0 || header[6] != 0 || header[7] != 34)
            throw new InvalidDataException();

        var headerRate = (header[18] << 12) | (header[19] << 4) | (header[20] >> 4);
        var headerChannels = ((header[20] >> 1) & 7) + 1;
        var headerBits = (((header[20] & 1) << 4) | (header[21] >> 4)) + 1;
        var samples = ((long)(header[21] & 15) << 32) | ((long)header[22] << 24) |
            ((long)header[23] << 16) | ((long)header[24] << 8) | header[25];
        if (headerRate != sampleRate || headerChannels != channels || headerBits != bitsPerSample ||
            bitsPerSample is not (8 or 16 or 24 or 32) || samples <= 0)
            throw new InvalidDataException();

        var md5 = header.AsSpan(26, 16).ToArray();
        // FLAC permits an all-zero (unspecified) MD5. Such files still need strict
        // decoding and an exact sample count; an unspecified count is never publishable.
        return new Integrity(checked(samples * channels * (bitsPerSample / 8)), md5.Any(value => value != 0) ? md5 : null);
    }
}
