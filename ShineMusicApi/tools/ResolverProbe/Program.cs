using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Extensions;
using ShineMusic.Common.Configuration;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;

return await ProbeRunner.RunAsync(args);

internal static class ProbeRunner
{
    private const long MaximumBytes = 64L * 1024 * 1024;
    private const long MaximumTotalBytes = 512L * 1024 * 1024;
    private const int MaximumHttpRequests = 64;
    private const int MaximumTransfers = 16;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true
    };
    private static readonly AsyncLocal<CaseResult?> CurrentCase = new();
    private static readonly AsyncLocal<string?> CurrentResolver = new();
    private static readonly SemaphoreSlim NetworkGate = new(2);
    private static SourceDownloadOptions sourceOptions = new();
    private static int httpRequests;
    private static int transferAttempts;
    private static long downloadedBytes;

    public static async Task<int> RunAsync(string[] args)
    {
        Cli cli;
        try { cli = Cli.Parse(args); }
        catch (Exception) { Console.Error.WriteLine("invalid_arguments; see tools/ResolverProbe/README.md"); return 2; }
        ProbeReport? report = null;
        string? temporary = null;
        List<Sample> samples = [];
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            // Resolve every caller path before changing cwd to the backend's content root.
            Directory.CreateDirectory(cli.Output);
            if (new[] { "report.json", "health.json", "candidate-health.json", "candidate-discovery.json", "runtime-description.json" }
                .Any(name => File.Exists(Path.Combine(cli.Output, name)))) throw new ProbeFailure("output_already_used");
            report = new ProbeReport { StartedAtUtc = DateTimeOffset.UtcNow, ResolveOnly = cli.ResolveOnly, TargetHash = TargetHash(cli.Target) };
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = [], ApplicationName = typeof(SourceDownloadOptionsBinding).Assembly.GetName().Name,
                ContentRootPath = cli.ContentRoot, EnvironmentName = cli.EnvironmentName
            });
            builder.Logging.ClearProviders();
            builder.Configuration.AddLocalInfrastructureEnvironment(cli.Repository, builder.Environment.EnvironmentName);
            var hosts = Path.Combine(cli.Repository, "config", "hosts.json");
            if (File.Exists(hosts)) builder.Configuration.AddJsonFile(hosts, optional: true, reloadOnChange: false);
            builder.Services.AddShineMusicOptions(builder.Configuration, builder.Environment);
            builder.Services.AddShineMusicMetadataModule();
            builder.Services.AddShineMusicMediaModule();
            foreach (var name in new[] { NeteaseSourceProvider.HttpClientName, MiguSourceProvider.HttpClientName,
                         AudiusSourceProvider.HttpClientName, JamendoSourceProvider.HttpClientName, YouTubeMusicSourceProvider.HttpClientName,
                         KuwoSourceProvider.HttpClientName, KugouSourceProvider.HttpClientName, QqSourceProvider.HttpClientName,
                         QianqianSourceProvider.HttpClientName, QishuiSourceProvider.HttpClientName, BilibiliSourceProvider.HttpClientName,
                         BodianSourceProvider.HttpClientName, HttpAudioUrlResolver.HttpClientName, HttpAudioUrlResolver.DownloadHttpClientName })
                builder.Services.AddHttpClient(name).AddHttpMessageHandler(() => new TrafficHandler(name));
            builder.Services.AddSingleton<IAudioUrlResolver>(services => new ObservedResolver(new HttpAudioUrlResolver(
                services.GetRequiredService<IHttpClientFactory>(), services.GetRequiredService<AudioResolverEndpointHealth>())));
            builder.Services.AddSingleton<NeteaseSourceProvider>();
            builder.Services.AddSingleton<MiguSourceProvider>();
            builder.Services.AddSingleton<QualityGate>();
            builder.Services.AddSingleton<FfmpegMediaService>();
            using var services = builder.Services.BuildServiceProvider();
            sourceOptions = services.GetRequiredService<IOptions<SourceDownloadOptions>>().Value;
            var ffmpeg = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
            Directory.SetCurrentDirectory(cli.ContentRoot);
            var runtime = DescribeRuntime(cli, builder.Configuration, ffmpeg);
            if (cli.DescribeRuntime)
            {
                await SaveNewAsync(Path.Combine(cli.Output, "runtime-description.json"), runtime);
                Console.WriteLine($"runtime-description.json configurationHash={runtime.EffectiveConfigHash} version={runtime.ProbeVersion}");
                report = null;
                return 0;
            }
            var inputPath = cli.CandidateHealth ? cli.CandidateSelections! : cli.Samples!;
            var initialInputHash = FileHash(inputPath);
            var initialManifestHash = FileHash(cli.Manifest!);
            var initialDispositionHash = FileHash(cli.Disposition!);
            samples = cli.DiscoverCandidates || cli.CandidateHealth ? LoadCandidateSamples(cli) : LoadSamples(cli);
            report = new ProbeReport
            {
                StartedAtUtc = DateTimeOffset.UtcNow, ResolveOnly = cli.ResolveOnly,
                ProbeKind = cli.DiscoverCandidates ? "source-download-candidate-discovery" : cli.CandidateHealth
                    ? "source-download-candidate-health" : "source-download-resolver-diagnostics",
                SelectedSampleCount = samples.Count, SampleOffset = cli.SampleOffset,
                TargetHash = TargetHash(cli.Target), ManifestHash = ManifestHash(cli.Manifest!), ManifestSha256 = initialManifestHash,
                DispositionHash = initialDispositionHash, SamplesHash = initialInputHash,
                CandidateSelectionsHash = cli.CandidateHealth ? initialInputHash : null,
                ControlsHash = cli.Controls is null ? null : FileHash(cli.Controls), Runtime = runtime,
                EffectiveConfigHash = runtime.EffectiveConfigHash
            };
            VerifyRuntime(cli, runtime);
            var attestationHash = runtime.AttestationHash;
            if (cli.DiscoverCandidates)
            {
                foreach (var sample in samples)
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    var discovery = await DiscoverCandidatesAsync(services, sample, cli.OriginalOnly, cancel.Token);
                    report.Discovery.Add(discovery);
                    Console.WriteLine($"taskId={sample.TaskId} discovery={discovery.Status} accepted={discovery.AcceptedMatches.Count}");
                }
                report.DiscoveryCompleted = report.Discovery.Count == samples.Count;
            }
            else
            {
                temporary = Directory.CreateTempSubdirectory("shine-resolver-probe-").FullName;
                if (cli.CheckEndpoints)
                {
                    var sample = samples.FirstOrDefault(sample => sample.Kind == "resolver_503" && sample.Provider == "netease");
                    if (sample is not null) await CheckConfiguredEndpointsAsync(services, sample, report, cancel.Token);
                }
                foreach (var number in Enumerable.Range(1, cli.Rounds))
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    var round = new RoundResult { RoundId = number, StartedAtUtc = DateTimeOffset.UtcNow };
                    report.Rounds.Add(round);
                    // Keep production provider and endpoint circuit state across both full rounds.
                    foreach (var sample in samples)
                    {
                        var result = await RunCaseAsync(services, sample, round.RoundId, temporary, cli.ResolveOnly, cancel.Token);
                        round.Cases.Add(result);
                        Console.WriteLine($"round={number} taskId={sample.TaskId} provider={result.Provider} status={result.Status}");
                    }
                    round.CompletedAtUtc = DateTimeOffset.UtcNow;
                }
            }
            report.BindingsStable = report.ManifestSha256 == FileHash(cli.Manifest!)
                && report.DispositionHash == FileHash(cli.Disposition!) && report.SamplesHash == FileHash(inputPath)
                && report.ControlsHash == (cli.Controls is null ? null : FileHash(cli.Controls))
                && (cli.RuntimeEvidence is null || attestationHash == FileHash(cli.RuntimeEvidence))
                && runtime.SourceHash == SourceHash(cli.Repository) && runtime.ProbeSourceHash == FileHash(Path.Combine(cli.Repository, "ShineMusicApi", "tools", "ResolverProbe", "Program.cs"))
                && runtime.Assemblies.All(item => item.RuntimeSha256 == OptionalFileHash(Path.Combine(cli.RuntimeDirectory, item.Name)))
                && runtime.ConfigurationContextHash == DescribeRuntime(cli, builder.Configuration, ffmpeg).ConfigurationContextHash;
            if (cli.RuntimeEvidence is not null) VerifyRuntime(cli, runtime);
        }
        catch (Exception exception)
        {
            if (report is null) { Console.Error.WriteLine(ErrorCode(exception)); return 2; }
            report.FatalError = ErrorCode(exception);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            if (report is not null)
            {
                report.Cancelled = cancel.IsCancellationRequested;
                try { if (temporary is not null) Directory.Delete(temporary, recursive: true); report.TemporaryAudioDeleted = true; }
                catch (Exception) { report.TemporaryAudioDeleted = false; }
                report.CompletedAtUtc = DateTimeOffset.UtcNow;
                report.HttpRequests = Volatile.Read(ref httpRequests);
                report.TransferAttempts = Volatile.Read(ref transferAttempts);
                report.DownloadedBytes = Volatile.Read(ref downloadedBytes);
                report.AcceptancePassed = !cli.DiscoverCandidates && !cli.ResolveOnly && !report.Cancelled && report.FatalError is null
                    && report.BindingsStable && report.TemporaryAudioDeleted && report.Rounds.Count == cli.Rounds && samples.Count > 0
                    && report.Rounds.All(round => round.CompletedAtUtc is not null && round.Cases.Count == samples.Count
                        && round.Cases.All(item => item.Status == "accepted"));
                var fresh = report.CompletedAtUtc - report.StartedAtUtc <= TimeSpan.FromSeconds(900)
                    && report.CompletedAtUtc - report.Runtime.ObservedAtUtc <= TimeSpan.FromSeconds(900)
                    && report.Runtime.AttestedAtUtc is { } attested && report.CompletedAtUtc - attested <= TimeSpan.FromSeconds(900);
                var common = report.Rounds.Select(round => round.Cases.Where(item => item.Prior503 && item.MediaValidated)
                    .Select(item => item.TaskId).ToHashSet(StringComparer.Ordinal)).ToArray();
                report.HealthEvidencePassed = !cli.CandidateHealth && report.AcceptancePassed && report.Runtime.Verified && report.Rounds.Count == 2
                    && common.Length == 2 && common[0].Intersect(common[1], StringComparer.Ordinal).Count() >= 2 && fresh;
                var expected = samples.Select(sample => (sample.TaskId, Provider: sample.Candidate?.Provider ?? sample.Provider,
                    TrackId: sample.Candidate?.ProviderTrackId ?? sample.ProviderTrackId)).ToHashSet();
                report.CandidateHealthEvidencePassed = cli.CandidateHealth && report.AcceptancePassed && report.Runtime.Verified && fresh
                    && report.Rounds.Count == 2 && report.Rounds.All(round => expected.SetEquals(round.Cases
                        .Where(item => item.MediaValidated && item.Candidates.Any(candidate => candidate.Status == "accepted" && !string.IsNullOrWhiteSpace(candidate.ResolverId)))
                        .Select(item => (item.TaskId, item.Provider, item.ProviderTrackId))))
                    && expected.All(identity => report.Rounds.Select(round => round.Cases.Single(item =>
                            (item.TaskId, item.Provider, item.ProviderTrackId) == identity).Candidates
                            .Single(candidate => candidate.Status == "accepted").ResolverId)
                        .Distinct(StringComparer.Ordinal).Count() == 1);
                try
                {
                    await SaveNewAsync(Path.Combine(cli.Output, "report.json"), report);
                    if (cli.DiscoverCandidates)
                        await SaveNewAsync(Path.Combine(cli.Output, "candidate-discovery.json"), new
                        {
                            schemaVersion = 1, probeKind = report.ProbeKind, generatedAtUtc = report.CompletedAtUtc,
                            report.ManifestHash, report.ManifestSha256, report.TargetHash, report.ConfigurationHash,
                            report.RuntimeArtifactHash, report.SamplesHash, report.DispositionHash, report.Runtime,
                            report.BindingsStable, report.DiscoveryCompleted, report.SampleOffset, report.SelectedSampleCount,
                            samples = report.Discovery
                        });
                    if (report.CandidateHealthEvidencePassed)
                        await SaveNewAsync(Path.Combine(cli.Output, "candidate-health.json"), new
                        {
                            schemaVersion = 1, probeKind = "source-download-candidate-health", generatedAtUtc = report.CompletedAtUtc,
                            startedAtUtc = report.StartedAtUtc, completedAtUtc = report.CompletedAtUtc,
                            report.ManifestHash, report.ManifestSha256, report.TargetHash, report.ConfigurationHash,
                            report.RuntimeArtifactHash, report.SamplesHash, report.CandidateSelectionsHash, report.DispositionHash, report.Runtime,
                            rounds = report.Rounds.Select(round => new
                            {
                                round = round.RoundId, round.StartedAtUtc, round.CompletedAtUtc,
                                samples = round.Cases.Select(CandidateHealthSample)
                            })
                        });
                    if (report.HealthEvidencePassed)
                        await SaveNewAsync(Path.Combine(cli.Output, "health.json"), new
                        {
                            schemaVersion = 1, probeKind = "source-download-recovery-health", purpose = "source_download_recovery_health", generatedAtUtc = report.CompletedAtUtc,
                            startedAtUtc = report.StartedAtUtc, completedAtUtc = report.CompletedAtUtc,
                            configurationHash = report.ConfigurationHash, effectiveConfigHash = report.EffectiveConfigHash,
                            targetHash = report.TargetHash, manifestHash = report.ManifestHash, manifestSha256 = report.ManifestSha256,
                            runtimeArtifactHash = report.Runtime.RuntimeArtifactHash, samplesHash = report.SamplesHash, report.Runtime,
                            rounds = report.Rounds.Select(round => new
                            {
                                round = round.RoundId, round.RoundId, round.StartedAtUtc, round.CompletedAtUtc,
                                samples = round.Cases.Where(item => item.Prior503).Select(HealthSample)
                            })
                        });
                }
                catch (Exception) { report.FatalError = "report_write_failed"; Console.Error.WriteLine("report_write_failed"); }
            }
        }
        if (report is null) return 2;
        Console.WriteLine($"report.json acceptancePassed={report.AcceptancePassed} healthEvidencePassed={report.HealthEvidencePassed} candidateHealthEvidencePassed={report.CandidateHealthEvidencePassed}");
        if (report.Cancelled) return 130;
        if (report.FatalError is not null || !report.TemporaryAudioDeleted) return 1;
        if (cli.DiscoverCandidates) return report.DiscoveryCompleted && report.BindingsStable ? 0 : 3;
        return report.AcceptancePassed && (cli.CandidateHealth ? report.CandidateHealthEvidencePassed : cli.Rounds == 1 || report.HealthEvidencePassed) ? 0 : 3;
    }

    private static RuntimeDescription DescribeRuntime(Cli cli, IConfiguration configuration, FfmpegOptions ffmpeg)
    {
        var assemblies = new[] { typeof(SourceDownloadOptionsBinding).Assembly, typeof(NeteaseSourceProvider).Assembly,
            typeof(SourceDownloadOptions).Assembly, typeof(LocalInfrastructureConfigurationExtensions).Assembly }
            .Distinct().Select(assembly => new AssemblyBinding(Path.GetFileName(assembly.Location), FileHash(assembly.Location),
                OptionalFileHash(Path.Combine(cli.RuntimeDirectory, Path.GetFileName(assembly.Location))))).ToList();
        var environment = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "http_proxy", "https_proxy",
                     "all_proxy", "no_proxy", "PATH", "SSL_CERT_FILE", "SSL_CERT_DIR", "CURL_CA_BUNDLE", "DOTNET_SYSTEM_NET_HTTP_USESOCKETSHTTPHANDLER" })
            environment[name] = Environment.GetEnvironmentVariable(name);
        var runtime = new RuntimeDescription
        {
            EnvironmentName = cli.EnvironmentName, ContentRootHash = HashText(NormalizePath(cli.ContentRoot)),
            TargetHash = TargetHash(cli.Target), EffectiveConfigHash = CanonicalHash(sourceOptions),
            SourceHash = SourceHash(cli.Repository), ProbeSourceHash = FileHash(Path.Combine(cli.Repository, "ShineMusicApi", "tools", "ResolverProbe", "Program.cs")),
            Assemblies = assemblies, EgressEnvironmentHash = CanonicalHash(environment),
            FfmpegSha256 = FileHash(FindExecutable(ffmpeg.ExecutablePath)),
            RuntimeArtifactHash = CanonicalHash(assemblies.ToDictionary(item => item.Name, item => item.RuntimeSha256, StringComparer.Ordinal)),
            FfprobeSha256 = FileHash(FindExecutable(ffmpeg.ProbeExecutablePath)),
            WorkerMode = configuration["Worker:Mode"] ?? "all",
            MaximumConcurrentDownloads = sourceOptions.Download.MaxConcurrentDownloads,
            ProbeVersion = FileHash(typeof(NeteaseSourceProvider).Assembly.Location),
            Version = OptionalFileHash(Path.Combine(cli.RuntimeDirectory, "ShineMusic.Service.dll")) ?? "unavailable"
        };
        runtime.ConfigurationContextHash = CanonicalHash(new
        {
            runtime.EnvironmentName, runtime.ContentRootHash, runtime.WorkerMode, runtime.EgressEnvironmentHash,
            runtime.FfmpegSha256, runtime.FfprobeSha256, ffmpegOptions = ffmpeg
        });
        return runtime;
    }

    private static void VerifyRuntime(Cli cli, RuntimeDescription runtime)
    {
        if (cli.RuntimeEvidence is null) { runtime.VerificationReason = "runtime_evidence_missing"; return; }
        try
        {
            var evidence = ReadJson<RuntimeEvidence>(cli.RuntimeEvidence);
            runtime.AttestationHash = FileHash(cli.RuntimeEvidence);
            runtime.AttestedAtUtc = evidence.ObservedAtUtc;
            if (!evidence.EnvironmentMatchesRunningBackend || !evidence.NetworkEgressMatchesRunningBackend || !evidence.BuildSourceVerified
                || evidence.ConfigurationHash != runtime.EffectiveConfigHash || evidence.ConfigurationContextHash != runtime.ConfigurationContextHash
                || evidence.TargetHash != runtime.TargetHash || evidence.SourceHash != runtime.SourceHash
                || evidence.Version != runtime.ProbeVersion || runtime.Version != runtime.ProbeVersion
                || evidence.EnvironmentName != runtime.EnvironmentName || evidence.ContentRootHash != runtime.ContentRootHash
                || runtime.Assemblies.Any(item => item.ProbeSha256 != item.RuntimeSha256)
                || evidence.ObservedAtUtc > DateTimeOffset.UtcNow.AddSeconds(30)
                || evidence.ObservedAtUtc < DateTimeOffset.UtcNow.AddMinutes(-15))
                throw new ProbeFailure("runtime_binding_mismatch");
            using var process = Process.GetProcessById(evidence.ProcessId);
            if (process.HasExited || process.MainModule?.FileName is not { } executable
                || Path.GetFileName(executable) != (OperatingSystem.IsWindows() ? "ShineMusic.Api.exe" : "ShineMusic.Api")
                || NormalizePath(Path.GetDirectoryName(executable)!) != NormalizePath(cli.RuntimeDirectory)
                || Math.Abs((new DateTimeOffset(process.StartTime.ToUniversalTime()) - evidence.ProcessStartedAtUtc).TotalSeconds) > 1)
                throw new ProbeFailure("runtime_process_mismatch");
            runtime.ProcessId = evidence.ProcessId;
            runtime.ProcessStartedAtUtc = evidence.ProcessStartedAtUtc;
            runtime.ObservedAtUtc = DateTimeOffset.UtcNow;
            runtime.Verified = true;
            runtime.VerificationReason = "matching_assemblies_process_and_operator_attestation";
        }
        catch (Exception exception) { runtime.Verified = false; runtime.VerificationReason = ErrorCode(exception); }
    }

    private static List<Sample> LoadSamples(Cli cli)
    {
        var input = ReadJson<SampleInput>(cli.Samples!);
        using var manifest = JsonDocument.Parse(File.ReadAllText(cli.Manifest!));
        using var disposition = JsonDocument.Parse(File.ReadAllText(cli.Disposition!));
        using var controls = cli.Controls is null ? null : JsonDocument.Parse(File.ReadAllText(cli.Controls));
        if (input.SchemaVersion != 1 || input.Samples is null || input.Samples.Count is < 1 or > 6
            || input.Samples.Select(item => item.TaskId).Distinct(StringComparer.Ordinal).Count() != input.Samples.Count)
            throw new ProbeFailure("invalid_samples");
        foreach (var sample in input.Samples)
        {
            if (!Guid.TryParseExact(sample.TaskId, "D", out var taskId) || taskId == Guid.Empty || taskId.ToString() != sample.TaskId
                || sample.Provider is not ("netease" or "migu")
                || sample.Candidate is not null
                || sample.Kind is not ("resolver_503" or "legacy_unknown" or "migu_failure" or "completed_control")
                || sample.Prior503 != (sample.Kind == "resolver_503")
                || !Regex.IsMatch(sample.ProviderTrackId, "^[A-Za-z0-9_-]{1,96}$", RegexOptions.CultureInvariant)
                || sample.Provider == "netease" && (!long.TryParse(sample.ProviderTrackId, out var id) || id <= 0)
                || string.IsNullOrWhiteSpace(sample.ExpectedTitle) || sample.ExpectedTitle.Length > 500
                || sample.ExpectedArtists is null || sample.ExpectedArtists.Count is < 1 or > 20 || sample.ExpectedArtists.Any(string.IsNullOrWhiteSpace)
                || sample.ExpectedDurationMs is < 1000 or > 1800000)
                throw new ProbeFailure("invalid_sample_fields");
            if (sample.Kind == "completed_control")
            {
                // The selected control IDs come from the coordinator's read-only DB snapshot.
                // An optional existing media-control artifact adds an independently hashed binding.
                if (controls is not null && !controls.RootElement.GetProperty("samples").EnumerateArray().Any(item =>
                        (Text(item, "task_id") ?? Text(item, "taskId")) == sample.TaskId && Text(item, "provider") == sample.Provider
                        && item.TryGetProperty("passed", out var passed) && passed.ValueKind == JsonValueKind.True))
                    throw new ProbeFailure("control_evidence_mismatch");
                continue;
            }
            var rows = manifest.RootElement.GetProperty("tasks").EnumerateArray().Where(item => Text(item, "id") == sample.TaskId).ToArray();
            var dispositions = disposition.RootElement.GetProperty("tasks").EnumerateArray().Where(item => Text(item, "id") == sample.TaskId).ToArray();
            if (rows.Length != 1 || dispositions.Length != 1) throw new ProbeFailure("sample_not_in_manifest_and_disposition");
            var row = rows[0];
            var artists = row.GetProperty("expectedArtists");
            var expectedArtists = artists.ValueKind == JsonValueKind.String
                ? JsonSerializer.Deserialize<List<string>>(artists.GetString()!)! : artists.Deserialize<List<string>>()!;
            if (Text(row, "expectedTitle") != sample.ExpectedTitle || !expectedArtists.SequenceEqual(sample.ExpectedArtists, StringComparer.Ordinal)
                || row.GetProperty("expectedDurationMs").GetInt64() != sample.ExpectedDurationMs
                || Text(row, "provider") != sample.Provider)
                throw new ProbeFailure("sample_identity_binding_mismatch");
            if (sample.Kind == "resolver_503" && (sample.Provider != "netease" || Text(row, "category") != "resolver_503")
                || sample.Kind == "legacy_unknown" && Text(row, "category") != "legacy_unknown"
                || sample.Kind == "migu_failure" && sample.Provider != "migu")
                throw new ProbeFailure("sample_historical_category_mismatch");
        }
        return input.Samples;
    }

    private static List<Sample> LoadCandidateSamples(Cli cli)
    {
        var path = cli.CandidateHealth ? cli.CandidateSelections! : cli.Samples!;
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new ProbeFailure("snapshot_size_limit");
        using var input = JsonDocument.Parse(File.ReadAllText(path));
        var root = input.RootElement;
        if (root.TryGetProperty("schemaVersion", out var version) && version.GetInt32() != 1)
            throw new ProbeFailure("invalid_snapshot_schema");
        var rows = root.TryGetProperty("samples", out var sampleRows) ? sampleRows : root.GetProperty("tasks");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is < 1 or > 375
            || cli.CandidateHealth && rows.GetArrayLength() > 6) throw new ProbeFailure("invalid_snapshot_count");
        var all = rows.EnumerateArray().Select(row => new Sample
        {
            TaskId = Text(row, "taskId") ?? Text(row, "id") ?? "",
            Provider = Text(row, "provider") ?? "", ProviderTrackId = Text(row, "providerTrackId") ?? "",
            ExpectedTitle = Text(row, "expectedTitle") ?? Text(row, "title") ?? "",
            ExpectedArtists = ReadArtists(row),
            ExpectedAlbum = Text(row, "expectedAlbumTitle") ?? Text(row, "expectedAlbum") ?? Text(row, "albumTitle"),
            ExpectedDurationMs = row.TryGetProperty("expectedDurationMs", out var duration) && duration.ValueKind == JsonValueKind.Number
                ? duration.GetInt64() : row.TryGetProperty("durationMs", out duration) && duration.ValueKind == JsonValueKind.Number ? duration.GetInt64() : 0,
            ExpectedUpdatedAtUtc = Text(row, "expectedUpdatedAtUtc") ?? Text(row, "updatedAtUtc"),
            SnapshotStatus = Text(row, "status"), Kind = "candidate_recovery",
            Candidate = row.TryGetProperty("candidate", out var candidate) && candidate.ValueKind == JsonValueKind.Object
                ? new CandidateReference { Provider = Text(candidate, "provider") ?? "", ProviderTrackId = Text(candidate, "providerTrackId") ?? "" } : null
        }).ToList();
        if (all.Any(sample => !Guid.TryParseExact(sample.TaskId, "D", out var id) || id == Guid.Empty || id.ToString() != sample.TaskId)
            || all.Select(sample => sample.TaskId).Distinct(StringComparer.Ordinal).Count() != all.Count)
            throw new ProbeFailure("invalid_or_duplicate_snapshot_task_id");
        var selected = cli.CandidateHealth ? all : all.Skip(cli.SampleOffset).Take(cli.SampleCount).ToList();
        if (selected.Count == 0) throw new ProbeFailure("empty_snapshot_batch");
        using var manifest = JsonDocument.Parse(File.ReadAllText(cli.Manifest!));
        using var disposition = JsonDocument.Parse(File.ReadAllText(cli.Disposition!));
        foreach (var sample in selected)
        {
            if (!ValidCandidateId(sample.Provider, sample.ProviderTrackId)
                || string.IsNullOrWhiteSpace(sample.ExpectedTitle) || sample.ExpectedTitle.Length > 500
                || sample.ExpectedArtists.Count is < 1 or > 20 || sample.ExpectedArtists.Any(artist => string.IsNullOrWhiteSpace(artist) || artist.Length > 300)
                || sample.ExpectedDurationMs is < 1000 or > 1800000 || sample.ExpectedAlbum?.Length > 500
                || sample.SnapshotStatus is not (null or "failed")) throw new ProbeFailure("invalid_candidate_sample_fields");
            if (sample.ExpectedUpdatedAtUtc is not { } stamp || !Regex.IsMatch(stamp,
                    "^\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,7})?(Z|[+]00:00)$", RegexOptions.CultureInvariant)
                || !DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var updated)
                || updated.Offset != TimeSpan.Zero || updated > DateTimeOffset.UtcNow.AddSeconds(30))
                throw new ProbeFailure("invalid_expected_updated_at_utc");
            if (cli.CandidateHealth && (sample.Candidate is null || !ValidCandidateId(sample.Candidate.Provider, sample.Candidate.ProviderTrackId))
                || cli.DiscoverCandidates && sample.Candidate is not null) throw new ProbeFailure("invalid_candidate_selection");
            var original = manifest.RootElement.GetProperty("tasks").EnumerateArray()
                .Where(row => (Text(row, "id") ?? Text(row, "taskId")) == sample.TaskId).ToArray();
            if (original.Length != 1 || disposition.RootElement.GetProperty("tasks").EnumerateArray()
                .Count(row => (Text(row, "id") ?? Text(row, "taskId")) == sample.TaskId) != 1)
                throw new ProbeFailure("sample_not_in_manifest_and_disposition");
            var row = original[0];
            if ((Text(row, "expectedTitle") ?? Text(row, "title")) != sample.ExpectedTitle
                || !ReadArtists(row).SequenceEqual(sample.ExpectedArtists, StringComparer.Ordinal)
                || row.GetProperty("expectedDurationMs").GetInt64() != sample.ExpectedDurationMs
                || Text(row, "provider") != sample.Provider)
                throw new ProbeFailure("sample_identity_binding_mismatch");
            // Older complete manifests omit albums and original provider IDs. Bind them when present;
            // refreshed metadata and timestamps are always separately byte-bound by samplesHash.
            var album = Text(row, "expectedAlbumTitle") ?? Text(row, "expectedAlbum");
            if (album is not null && album != sample.ExpectedAlbum
                || Text(row, "providerTrackId") is { } originalId && originalId != sample.ProviderTrackId)
                throw new ProbeFailure("sample_original_metadata_binding_mismatch");
        }
        return selected;
    }

    private static List<string> ReadArtists(JsonElement row)
    {
        var value = row.TryGetProperty("expectedArtists", out var artists) ? artists
            : row.TryGetProperty("artists", out artists) ? artists : default;
        return value.ValueKind == JsonValueKind.String ? JsonSerializer.Deserialize<List<string>>(value.GetString()!) ?? []
            : value.ValueKind == JsonValueKind.Array ? value.Deserialize<List<string>>() ?? [] : [];
    }

    private static bool ValidCandidateId(string provider, string trackId) =>
        Regex.IsMatch(provider, "^[a-z][a-z0-9_]{0,31}$", RegexOptions.CultureInvariant)
        && Regex.IsMatch(trackId, "^[A-Za-z0-9_:-]{1,128}$", RegexOptions.CultureInvariant)
        && (provider != "netease" || long.TryParse(trackId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0);

    private static IdentityDecision EvaluateCandidateIdentity(Sample sample, SourceSearchResult detail)
    {
        // Evaluate's compatibility contract compares the primary artist only. Reuse the same
        // production matcher once for EVERY expected artist, retaining album/duration/version gates.
        var decisions = sample.ExpectedArtists.Select(artist => TrackIdentityMatcher.Evaluate(
            new(sample.ExpectedTitle, new[] { artist }, sample.ExpectedDurationMs, sample.ExpectedAlbum),
            new(detail.Title, detail.Artists, detail.DurationMs, detail.AlbumTitle))).ToArray();
        return decisions.FirstOrDefault(decision => decision.Verdict != IdentityVerdict.Matched) ?? decisions[0];
    }

    internal static async Task<DiscoverySampleResult> DiscoverCandidatesAsync(ServiceProvider services, Sample sample,
        bool originalOnly, CancellationToken cancellationToken)
    {
        var result = new DiscoverySampleResult { TaskId = sample.TaskId, ExpectedUpdatedAtUtc = sample.ExpectedUpdatedAtUtc };
        var access = services.GetRequiredService<ProviderAccessService>();
        var search = services.GetRequiredService<ISearchAggregator>();
        var diagnostic = new CaseResult { TaskId = sample.TaskId, Stage = "candidate_metadata" };
        CurrentCase.Value = diagnostic;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(120));
        var seen = new HashSet<(string, string)>();
        var metadataLookups = 0;
        async Task InspectAsync(string providerName, string trackId, bool original)
        {
            budget.Token.ThrowIfCancellationRequested();
            if (!seen.Add((providerName, trackId))) return;
            var outcome = new DiscoveryOutcome { Provider = Code(providerName),
                ProviderTrackId = ValidCandidateId(providerName, trackId) ? trackId : null, OriginalCandidate = original };
            result.Outcomes.Add(outcome);
            try
            {
                if (!ValidCandidateId(providerName, trackId)) throw new ProbeFailure("invalid_provider_candidate_id");
                if (!access.IsDownloadConfigured(providerName)) throw new ProbeFailure("source_disabled_for_download");
                var provider = access.RequireDownloadProvider(providerName);
                if (metadataLookups >= 8) throw new ProbeFailure("candidate_metadata_lookup_limit");
                metadataLookups++;
                diagnostic.Stage = "candidate_metadata";
                var detail = await access.GetMetadataAsync(providerName, trackId, budget.Token);
                if (detail is null) throw new ProbeFailure("metadata_unavailable");
                if (detail.Provider != providerName || detail.ProviderTrackId != trackId) throw new ProbeFailure("metadata_track_id_mismatch");
                var identity = EvaluateCandidateIdentity(sample, detail);
                outcome.IdentityReason = Code(identity.ReasonCode);
                outcome.TitleStatus = identity.Title?.Status.ToString();
                outcome.ArtistsStatus = identity.Artists?.Status.ToString();
                outcome.AlbumStatus = identity.Album?.Status.ToString();
                outcome.DurationStatus = identity.Duration?.Status.ToString();
                outcome.ExpectedArtistsChecked = sample.ExpectedArtists.Count;
                outcome.IdentityAccepted = identity.Verdict == IdentityVerdict.Matched;
                if (!outcome.IdentityAccepted) throw new ProbeFailure("metadata_identity_rejected");
                diagnostic.Stage = "downloadability_precheck";
                var canDownload = await provider.CanDownloadAsync(trackId, budget.Token);
                budget.Token.ThrowIfCancellationRequested();
                if (!canDownload) throw new ProbeFailure("provider_reports_not_downloadable");
                outcome.Status = "accepted_metadata_match_requires_media_health";
                result.AcceptedMatches.Add(new Sample
                {
                    TaskId = sample.TaskId, Kind = "candidate_recovery", Provider = sample.Provider, ProviderTrackId = sample.ProviderTrackId,
                    ExpectedTitle = sample.ExpectedTitle, ExpectedArtists = sample.ExpectedArtists.ToList(), ExpectedAlbum = sample.ExpectedAlbum,
                    ExpectedDurationMs = sample.ExpectedDurationMs, ExpectedUpdatedAtUtc = sample.ExpectedUpdatedAtUtc,
                    Candidate = new CandidateReference { Provider = providerName, ProviderTrackId = trackId }
                });
            }
            catch (Exception exception)
            {
                outcome.Status = ErrorCode(exception);
                // A definitive rejection completes this candidate; a failed lookup or precheck does not.
                if (outcome.Status is not ("metadata_identity_rejected" or "provider_reports_not_downloadable"))
                    result.DiscoveryComplete = false;
                budget.Token.ThrowIfCancellationRequested();
            }
        }
        try
        {
            // Always inspect the real original ID, including when cross-source changes are unwanted.
            await InspectAsync(sample.Provider, sample.ProviderTrackId, original: true);
            if (!originalOnly)
            {
                var providers = search.Providers.Where(provider => access.IsDownloadConfigured(provider.ProviderName)
                        && provider.SearchEnabled && search.FindLegacyProvider(provider.ProviderName)?.IsEnabled == true)
                    .OrderBy(provider => provider.ProviderName == "netease" ? 0 : provider.ProviderName == "migu" ? 1 : 2)
                    .ThenByDescending(provider => provider.Priority)
                    .DistinctBy(provider => provider.ProviderName).ToArray();
                var keyword = sample.ExpectedTitle + " " + string.Join(" ", sample.ExpectedArtists);
                var queues = new List<(string Provider, Queue<SourceSearchResult> Candidates)>();
                var queued = new HashSet<(string, string)>(seen);
                // Search every eligible source before spending the remaining metadata allowance.
                foreach (var provider in providers)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    var candidates = new Queue<SourceSearchResult>();
                    queues.Add((provider.ProviderName, candidates));
                    try
                    {
                        access.RequireDownloadProvider(provider.ProviderName);
                        diagnostic.Stage = "candidate_search";
                        var found = await search.SearchAsync(keyword, new[] { provider.ProviderName }, 6, budget.Token);
                        budget.Token.ThrowIfCancellationRequested();
                        if (found.Outcomes.Count == 0)
                        {
                            result.DiscoveryComplete = false;
                            result.Outcomes.Add(new DiscoveryOutcome { Provider = provider.ProviderName, Status = "search_not_dispatchable" });
                        }
                        foreach (var source in found.Outcomes)
                        {
                            if (source.ErrorCode is not null || source.Results.Count == 0)
                            {
                                if (source.ErrorCode is not null) result.DiscoveryComplete = false;
                                result.Outcomes.Add(new DiscoveryOutcome { Provider = provider.ProviderName,
                                    Status = source.ErrorCode is null ? "no_search_results" : Code(source.ErrorCode) });
                            }
                        }
                        foreach (var candidate in found.Outcomes.SelectMany(source => source.Results).Take(6))
                        {
                            if (candidate.Provider != provider.ProviderName)
                            {
                                result.DiscoveryComplete = false;
                                result.Outcomes.Add(new DiscoveryOutcome { Provider = provider.ProviderName, Status = "search_provider_identity_mismatch" });
                                continue;
                            }
                            if (queued.Add((candidate.Provider, candidate.ProviderTrackId))) candidates.Enqueue(candidate);
                        }
                    }
                    catch (Exception exception)
                    {
                        result.DiscoveryComplete = false;
                        result.Outcomes.Add(new DiscoveryOutcome { Provider = provider.ProviderName, Status = ErrorCode(exception) });
                        budget.Token.ThrowIfCancellationRequested();
                    }
                }
                // One candidate per source per pass prevents earlier sources from exhausting all eight lookups.
                while (metadataLookups < 8 && queues.Any(source => source.Candidates.Count > 0))
                {
                    foreach (var source in queues)
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        if (metadataLookups >= 8) break;
                        if (!source.Candidates.TryDequeue(out var candidate)) continue;
                        await InspectAsync(candidate.Provider, candidate.ProviderTrackId, original: false);
                    }
                }
                foreach (var source in queues.Where(source => source.Candidates.Count > 0))
                {
                    result.DiscoveryComplete = false;
                    result.Outcomes.Add(new DiscoveryOutcome { Provider = source.Provider, Status = "candidate_metadata_lookup_limit" });
                }
            }
            budget.Token.ThrowIfCancellationRequested();
            result.Status = result.AcceptedMatches.Count > 0 ? "metadata_matches_found_requires_media_health"
                : result.DiscoveryComplete ? "no_accepted_candidate" : "candidate_discovery_incomplete";
        }
        catch (Exception exception)
        {
            result.DiscoveryComplete = false;
            result.Status = ErrorCode(exception);
        }
        finally { result.Diagnostics.AddRange(diagnostic.Diagnostics); CurrentCase.Value = null; }
        return result;
    }

    private static async Task<CaseResult> RunCaseAsync(ServiceProvider services, Sample sample, int round, string temporary,
        bool resolveOnly, CancellationToken cancellationToken)
    {
        var providerName = sample.Candidate?.Provider ?? sample.Provider;
        var trackId = sample.Candidate?.ProviderTrackId ?? sample.ProviderTrackId;
        var result = new CaseResult
        {
            RoundId = round, TaskId = sample.TaskId, Provider = providerName, ProviderTrackId = trackId,
            OriginalProvider = sample.Provider, OriginalProviderTrackId = sample.ProviderTrackId, ExpectedUpdatedAtUtc = sample.ExpectedUpdatedAtUtc,
            SampleKind = sample.Kind, Prior503 = sample.Candidate is null && sample.Kind == "resolver_503", StartedAtUtc = DateTimeOffset.UtcNow,
            ExpectedDurationMs = sample.ExpectedDurationMs,
            ExpectedIdentityHash = CanonicalHash(new { sample.ExpectedTitle, sample.ExpectedArtists, sample.ExpectedDurationMs, sample.ExpectedAlbum })
        };
        CurrentCase.Value = result;
        var timer = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            var access = sample.Candidate is null ? null : services.GetRequiredService<ProviderAccessService>();
            if (access is not null && !access.IsDownloadConfigured(providerName)) throw new ProbeFailure("source_disabled_for_download");
            IMusicSourceProvider provider = access is not null ? access.RequireDownloadProvider(providerName)
                : providerName == "netease" ? services.GetRequiredService<NeteaseSourceProvider>() : services.GetRequiredService<MiguSourceProvider>();
            if (!provider.IsEnabled) throw new ProbeFailure("provider_disabled_in_effective_config");
            result.Stage = "metadata";
            var detail = access is null ? await provider.GetTrackAsync(trackId, budget.Token)
                : await access.GetMetadataAsync(providerName, trackId, budget.Token);
            if (detail is null) throw new ProbeFailure("metadata_unavailable");
            if (detail.ProviderTrackId != trackId || detail.Provider != providerName) throw new ProbeFailure("metadata_track_id_mismatch");
            var identity = sample.Candidate is not null ? EvaluateCandidateIdentity(sample, detail)
                : TrackIdentityMatcher.Evaluate(new(sample.ExpectedTitle, sample.ExpectedArtists, sample.ExpectedDurationMs, sample.ExpectedAlbum),
                    new(detail.Title, detail.Artists, detail.DurationMs, detail.AlbumTitle));
            result.ExpectedArtistsChecked = sample.Candidate is null ? 1 : sample.ExpectedArtists.Count;
            result.IdentityReason = Code(identity.ReasonCode);
            result.IdentityValidated = identity.Verdict == IdentityVerdict.Matched;
            if (!result.IdentityValidated) throw new ProbeFailure("metadata_identity_mismatch");
            var gate = services.GetRequiredService<QualityGate>();
            result.Stage = "resolve";
            if (provider is ISourceFileDownloader downloader)
            {
                // Migu resolves through its production curl path; other file providers resolve internally.
                var resolved = provider is MiguSourceProvider ? await provider.ResolveDownloadAsync(trackId, budget.Token) : null;
                var candidate = new CandidateResult { ResolverId = resolved is null ? providerName + ":production-file-downloader"
                        : CandidateResolverId(resolved, providerName), DeclaredQuality = Code(resolved?.Quality),
                    DeclaredContainer = Code(resolved?.Container), DeclaredBitrateKbps = resolved?.BitrateKbps,
                    HttpStatusEvidence = provider is MiguSourceProvider ? "not_exposed_by_production_migu_curl_downloader" : "not_exposed_by_production_file_downloader" };
                result.Candidates.Add(candidate);
                result.ResolutionSucceeded = resolved is not null;
                if (resolveOnly) { candidate.Status = "resolve_only_not_health_evidence"; result.Status = candidate.Status; return result; }
                result.Stage = "provider_download";
                var directory = Directory.CreateDirectory(Path.Combine(temporary, Guid.NewGuid().ToString("N"))).FullName;
                var candidateTimer = Stopwatch.StartNew();
                try
                {
                    ReserveTransfer();
                    using var downloadBudget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    var download = downloader.DownloadToFileAsync(trackId, directory, "sample", downloadBudget.Token);
                    // The real provider owns subprocesses/retries. Bound its scratch output while it runs.
                    var limitExceeded = false;
                    while (!download.IsCompleted)
                    {
                        var size = DirectoryBytes(directory);
                        if (size > MaximumBytes || size + Volatile.Read(ref downloadedBytes) > MaximumTotalBytes)
                        { limitExceeded = true; downloadBudget.Cancel(); break; }
                        await Task.WhenAny(download, Task.Delay(100, budget.Token));
                        if (budget.IsCancellationRequested) { downloadBudget.Cancel(); break; }
                    }
                    SourceFileDownload file;
                    try { file = await download; }
                    catch (Exception) when (limitExceeded) { throw new ProbeFailure("provider_download_byte_limit"); }
                    var sizeBytes = new FileInfo(file.FilePath).Length;
                    if (limitExceeded || sizeBytes <= 0 || sizeBytes > MaximumBytes) throw new ProbeFailure("provider_download_byte_limit");
                    if (Interlocked.Add(ref downloadedBytes, sizeBytes) > MaximumTotalBytes) throw new ProbeFailure("total_byte_budget_exhausted");
                    candidate.SizeBytes = sizeBytes;
                    candidate.Sha256 = FileHash(file.FilePath);
                    result.ResolutionSucceeded = true;
                    candidate.DeclaredQuality = Code(file.Quality);
                    result.DownloadSucceeded = true;
                    await ValidateMediaAsync(services, sample, detail, result, candidate, file.FilePath, budget.Token);
                }
                catch (Exception exception) { candidate.Status = ErrorCode(exception); throw; }
                finally { candidate.ElapsedMs = candidateTimer.ElapsedMilliseconds; Directory.Delete(directory, recursive: true); }
            }
            else
            {
                await using var iterator = ResolveCandidatesAsync(provider, trackId, gate.GetAllowedQualityChain(), budget.Token).GetAsyncEnumerator(budget.Token);
                while (result.Candidates.Count < 4 && await iterator.MoveNextAsync())
                {
                    var resolved = iterator.Current;
                    var candidate = new CandidateResult { ResolverId = CandidateResolverId(resolved, providerName), DeclaredQuality = Code(resolved.Quality),
                        DeclaredContainer = Code(resolved.Container), DeclaredBitrateKbps = resolved.BitrateKbps };
                    result.Candidates.Add(candidate);
                    result.ResolutionSucceeded = true;
                    if (!gate.IsCandidateAllowed(resolved.IsLossless, resolved.BitrateKbps)) { candidate.Status = "declaration_below_policy"; continue; }
                    if (resolveOnly) { candidate.Status = "resolve_only_not_health_evidence"; result.Status = candidate.Status; return result; }
                    var path = Path.Combine(temporary, Guid.NewGuid().ToString("N") + ".audio");
                    var candidateTimer = Stopwatch.StartNew();
                    try
                    {
                        result.Stage = "download";
                        var transfer = await TransferAsync(services.GetRequiredService<IHttpClientFactory>(), resolved, path, budget.Token);
                        candidate.HttpStatus = transfer.Status;
                        candidate.HttpStatusEvidence = "observed_http_response";
                        candidate.SizeBytes = transfer.Size;
                        candidate.Sha256 = transfer.Hash;
                        result.DownloadSucceeded = true;
                        await ValidateMediaAsync(services, sample, detail, result, candidate, path, budget.Token);
                        if (result.MediaValidated) break;
                    }
                    catch (Exception exception)
                    {
                        candidate.Status = ErrorCode(exception);
                        if (exception is HttpRequestException http) candidate.HttpStatus = (int?)http.StatusCode;
                        if (exception is OperationCanceledException or ProbeFailure) throw;
                    }
                    finally { candidate.ElapsedMs = candidateTimer.ElapsedMilliseconds; if (File.Exists(path)) File.Delete(path); }
                    result.Stage = "resolve";
                }
            }
            if (!result.MediaValidated) result.Status = "no_accepted_media";
        }
        catch (Exception exception) { result.Status = ErrorCode(exception); }
        finally
        {
            result.ElapsedMs = timer.ElapsedMilliseconds;
            result.FinishTiming();
            result.ObservedAtUtc = DateTimeOffset.UtcNow;
            CurrentCase.Value = null;
        }
        return result;
    }

    private static string CandidateResolverId(SourceDownloadInfo candidate, string provider) =>
        candidate.ResolverId is null ? provider + ":official" : EndpointId(candidate.ResolverId);

    private static async IAsyncEnumerable<SourceDownloadInfo> ResolveCandidatesAsync(IMusicSourceProvider provider, string trackId,
        IReadOnlyList<AudioQualityLevel> qualityChain, [EnumeratorCancellation] CancellationToken token)
    {
        if (provider is ILazySourceDownloadProvider lazy)
        {
            await foreach (var candidate in lazy.ResolveDownloadCandidatesLazilyAsync(trackId, qualityChain, token)) yield return candidate;
        }
        else if (provider is IQualityLadderProvider ladder)
        {
            foreach (var candidate in (await ladder.ResolveDownloadCandidatesAsync(trackId, token)).Take(4)) yield return candidate;
        }
        else yield return await provider.ResolveDownloadAsync(trackId, token);
    }

    private static async Task ValidateMediaAsync(ServiceProvider services, Sample sample, SourceSearchResult detail,
        CaseResult result, CandidateResult candidate, string path, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        result.Stage = "media_probe";
        var media = services.GetRequiredService<FfmpegMediaService>();
        candidate.Probe = await media.ProbeAsync(path, token);
        candidate.DurationMatches = candidate.Probe.DurationMs is > 0
            && DurationMatches(candidate.Probe.DurationMs.Value, sample.ExpectedDurationMs)
            && (detail.DurationMs is null or <= 0 || DurationMatches(candidate.Probe.DurationMs.Value, detail.DurationMs.Value));
        candidate.QualityAccepted = services.GetRequiredService<QualityGate>().IsAcceptableForLibrary(candidate.Probe.Codec, candidate.Probe.Container, candidate.Probe.BitrateKbps);
        result.Stage = "full_decode";
        // This production method reads every audio frame; native FLAC also checks promised PCM count/MD5.
        await media.ValidateCompleteAsync(path, token);
        candidate.FullDecodePassed = true;
        candidate.MediaValidationElapsedMs = timer.ElapsedMilliseconds;
        result.DurationMatches = candidate.DurationMatches;
        result.QualityAccepted = candidate.QualityAccepted;
        result.FullDecodePassed = candidate.FullDecodePassed;
        result.MediaValidated = result.IdentityValidated && candidate.DurationMatches && candidate.QualityAccepted && candidate.FullDecodePassed;
        candidate.Status = result.MediaValidated ? "accepted" : "duration_or_quality_rejected";
        if (result.MediaValidated) { result.Status = "accepted"; result.Stage = "complete"; }
    }

    private static bool DurationMatches(long actual, long expected) => Math.Abs(actual - expected) <= Math.Max(3000, expected * 0.05);

    private static async Task<(long Size, string Hash, int Status)> TransferAsync(IHttpClientFactory factory,
        SourceDownloadInfo candidate, string path, CancellationToken token)
    {
        ReserveTransfer();
        if (!PublicAudioHttpTransport.IsAllowedUri(candidate.DownloadUrl)) throw new ProbeFailure("non_public_audio_url");
        // All audio CDN requests, including official candidates, use the credential-free production transport.
        using var client = factory.CreateClient(HttpAudioUrlResolver.DownloadHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, candidate.DownloadUrl);
        foreach (var (key, value) in candidate.RequestHeaders ?? new Dictionary<string, string>())
        {
            if (!new[] { "Referer", "Origin", "User-Agent", "Accept", "Accept-Language" }.Contains(key, StringComparer.OrdinalIgnoreCase)
                || value.Length > 4096 || value.Contains('\r') || value.Contains('\n')) throw new ProbeFailure("unsupported_download_header");
            request.Headers.TryAddWithoutValidation(key, value);
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("complete_response_required", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > MaximumBytes) throw new ProbeFailure("size_limit");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = File.Create(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            total += read;
            if (total > MaximumBytes) throw new ProbeFailure("size_limit");
            if (Interlocked.Add(ref downloadedBytes, read) > MaximumTotalBytes) throw new ProbeFailure("total_byte_budget_exhausted");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (response.Content.Headers.ContentLength is { } length && length != total) throw new ProbeFailure("length_mismatch");
        if (total == 0) throw new ProbeFailure("empty_download");
        return (total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), (int)response.StatusCode);
    }

    private static void ReserveTransfer()
    {
        if (Interlocked.Increment(ref transferAttempts) > MaximumTransfers) throw new ProbeFailure("transfer_budget_exhausted");
        if (Volatile.Read(ref downloadedBytes) >= MaximumTotalBytes) throw new ProbeFailure("total_byte_budget_exhausted");
    }
    private static long DirectoryBytes(string directory)
    {
        long total = 0;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            try { total += new FileInfo(path).Length; }
            catch (FileNotFoundException) { } // Production tone fallback may remove a rejected file between polls.
        }
        return total;
    }

    private static async Task CheckConfiguredEndpointsAsync(ServiceProvider services, Sample sample, ProbeReport report, CancellationToken token)
    {
        if (!sourceOptions.Netease.VipFallback.Enabled) return;
        foreach (var (endpoint, index) in sourceOptions.Netease.VipFallback.Endpoints.Select((endpoint, index) => (endpoint, index))
                     .Where(item => item.endpoint.Enabled).OrderBy(item => item.endpoint.Type == VipFallbackEndpointTypes.GdStudio ? 0 : 1).Take(2))
        {
            var resolverId = string.IsNullOrWhiteSpace(endpoint.Id) ? $"netease:fallback:{index}:{endpoint.Type}" : $"netease:fallback:{endpoint.Id}";
            var diagnostic = new CaseResult { TaskId = sample.TaskId, Provider = sample.Provider, ProviderTrackId = sample.ProviderTrackId,
                SampleKind = "configured_endpoint_diagnostic", Stage = "resolve", StartedAtUtc = DateTimeOffset.UtcNow };
            CurrentCase.Value = diagnostic;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(30));
            var timer = Stopwatch.StartNew();
            try
            {
                var level = endpoint.Levels.FirstOrDefault(level => level is "320" or "exhigh" or "999" or "lossless") ?? endpoint.Levels.FirstOrDefault();
                if (level is null) throw new ProbeFailure("configured_endpoint_has_no_level");
                var candidate = await services.GetRequiredService<IAudioUrlResolver>().ResolveAsync(new("netease", sample.ProviderTrackId,
                    level, resolverId, endpoint, Math.Min(30, sourceOptions.Netease.VipFallback.TimeoutSeconds)), budget.Token);
                diagnostic.Status = candidate is null ? "no_candidate_observed" : "candidate_available_not_downloaded";
            }
            catch (Exception exception) { diagnostic.Status = ErrorCode(exception); }
            finally
            {
                diagnostic.FinishTiming();
                diagnostic.ElapsedMs = timer.ElapsedMilliseconds; diagnostic.ObservedAtUtc = DateTimeOffset.UtcNow;
                report.EndpointDiagnostics.Add(diagnostic); CurrentCase.Value = null;
            }
        }
    }

    private sealed class ObservedResolver(IAudioUrlResolver inner) : IAudioUrlResolver
    {
        public async Task<SourceDownloadInfo?> ResolveAsync(AudioUrlResolveRequest request, CancellationToken token)
        {
            var previous = CurrentResolver.Value;
            CurrentResolver.Value = EndpointId(request.ResolverId);
            var timer = Stopwatch.StartNew();
            try
            {
                return await inner.ResolveAsync(request with
                {
                    Diagnostic = diagnostic =>
                    {
                        CurrentCase.Value?.Diagnostics.Add(new(DateTimeOffset.UtcNow, CurrentResolver.Value!, Code(diagnostic.Stage),
                            Code(diagnostic.Code), diagnostic.HttpStatus, timer.ElapsedMilliseconds));
                        request.Diagnostic?.Invoke(diagnostic);
                    }
                }, token);
            }
            finally { CurrentResolver.Value = previous; }
        }
    }

    private sealed class TrafficHandler(string clientName) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref httpRequests) > MaximumHttpRequests) throw new ProbeFailure("http_request_budget_exhausted");
            if (clientName is HttpAudioUrlResolver.HttpClientName or HttpAudioUrlResolver.DownloadHttpClientName)
                AssertCredentialIsolation(request, clientName == HttpAudioUrlResolver.DownloadHttpClientName);
            var timer = Stopwatch.StartNew();
            var endpoint = CurrentResolver.Value ?? (clientName == HttpAudioUrlResolver.DownloadHttpClientName ? "isolated_audio_download" : clientName + ":official");
            var stage = clientName == HttpAudioUrlResolver.HttpClientName ? "resolver_http" : CurrentCase.Value?.Stage ?? "http";
            await NetworkGate.WaitAsync(token);
            try
            {
                var response = await base.SendAsync(request, token);
                CurrentCase.Value?.Diagnostics.Add(new(DateTimeOffset.UtcNow, endpoint, stage,
                    response.IsSuccessStatusCode ? "http_ok" : "http_error", (int)response.StatusCode, timer.ElapsedMilliseconds));
                if (clientName == NeteaseSourceProvider.HttpClientName && CurrentCase.Value is { } current
                    && Uri.TryCreate(sourceOptions.Netease.PlayerUrlBaseUrl, UriKind.Absolute, out var official)
                    && request.RequestUri?.AbsolutePath == official.AbsolutePath && response.IsSuccessStatusCode)
                {
                    try
                    {
                        // Read only fixed business-status fields; never retain URLs, payloads or exception text.
                        if (response.Content.Headers.ContentLength is <= 1048576)
                        {
                            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                            if (document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                                && data.GetArrayLength() > 0 && data[0].ValueKind == JsonValueKind.Object)
                            {
                                var item = data[0];
                                current.OfficialResponses.Add(new(Number(item, "code"), Number(item, "br"),
                                    item.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(url.GetString()),
                                    item.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)));
                            }
                        }
                    }
                    catch (JsonException) { }
                    catch { response.Dispose(); throw; }
                }
                return response;
            }
            catch (Exception exception)
            {
                CurrentCase.Value?.Diagnostics.Add(new(DateTimeOffset.UtcNow, endpoint, stage, ErrorCode(exception),
                    exception is HttpRequestException http ? (int?)http.StatusCode : null, timer.ElapsedMilliseconds));
                throw;
            }
            finally { NetworkGate.Release(); }
        }
    }

    private static void AssertCredentialIsolation(HttpRequestMessage request, bool download)
    {
        var officialSecrets = new[] { sourceOptions.Netease.Cookie, sourceOptions.Migu.Cookie, sourceOptions.Kuwo.Cookie,
                sourceOptions.Kugou.Cookie, sourceOptions.Qq.Cookie, sourceOptions.Qishui.Cookie }
            .Where(cookie => !string.IsNullOrWhiteSpace(cookie))
            .SelectMany(cookie => cookie.Split(';').SelectMany(part => new[] { part.Trim(), part.Contains('=') ? part[(part.IndexOf('=') + 1)..].Trim() : part.Trim() }))
            .Where(value => value.Length >= 8).ToArray();
        foreach (var header in request.Headers)
        {
            if (download && (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                || header.Value.Any(value => officialSecrets.Any(secret => value.Contains(secret, StringComparison.Ordinal))))
                throw new ProbeFailure("official_credential_isolation_rejected");
        }
    }

    private static string EndpointId(string? resolverId)
    {
        if (resolverId is "netease:official" or "migu:official") return resolverId;
        for (var index = 0; index < sourceOptions.Netease.VipFallback.Endpoints.Count; index++)
        {
            var endpoint = sourceOptions.Netease.VipFallback.Endpoints[index];
            var id = string.IsNullOrWhiteSpace(endpoint.Id) ? $"netease:fallback:{index}:{endpoint.Type}" : $"netease:fallback:{endpoint.Id}";
            if (id == resolverId) return $"netease:fallback:{index}:{Code(endpoint.Type)}";
        }
        return "resolver_" + HashText(resolverId ?? "unknown")[..12];
    }

    private static string ErrorCode(Exception exception) => exception switch
    {
        ProbeFailure failure => failure.Code,
        AudioUrlResolutionException resolution => Code(resolution.ReasonCode),
        OperationCanceledException or TimeoutException => "timeout_or_cancelled",
        HttpRequestException { StatusCode: { } status } => "http_" + ((int)status).ToString(CultureInfo.InvariantCulture),
        HttpRequestException request => "transport_" + Code(request.HttpRequestError.ToString()),
        MediaProcessingException media => "media_" + Code(media.Code),
        SourceUnavailableException => "source_unavailable",
        OptionsValidationException => "effective_options_invalid",
        JsonException => "invalid_json", IOException => "io_error", UnauthorizedAccessException => "access_denied",
        _ => "unexpected_error"
    };

    private static string Code(string? value) => value is not null && Regex.IsMatch(value, "^[A-Za-z][A-Za-z0-9_:-]{0,79}$", RegexOptions.CultureInvariant) ? value : "redacted";
    private static string? Text(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int? Number(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    private static T ReadJson<T>(string path) where T : class => JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions) ?? throw new ProbeFailure("invalid_json");
    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static string FileHash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
    private static string? OptionalFileHash(string path) => File.Exists(path) ? FileHash(path) : null;
    private static string NormalizePath(string path) => OperatingSystem.IsWindows() ? Path.GetFullPath(path).TrimEnd('\\', '/').ToUpperInvariant() : Path.GetFullPath(path).TrimEnd('/');
    private static string TargetHash(string target) => HashText(new Uri(target).GetLeftPart(UriPartial.Authority) + "/api/v1/admin/source-downloads/tasks");
    private static string ManifestHash(string path)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(path));
        var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in manifest.RootElement.GetProperty("tasks").EnumerateArray())
        {
            if (!Guid.TryParse(Text(item, "id"), out var id) || id == Guid.Empty) throw new ProbeFailure("invalid_manifest_id");
            var stamp = Text(item, "updatedAtUtc") ?? "";
            if (!Regex.IsMatch(stamp, "(Z|[+]00:00)$", RegexOptions.CultureInvariant)) throw new ProbeFailure("invalid_manifest_utc");
            var utc = DateTimeOffset.Parse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None).UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
            if (!rows.TryAdd(id.ToString(), utc)) throw new ProbeFailure("duplicate_manifest_id");
        }
        if (rows.Count == 0) throw new ProbeFailure("invalid_manifest");
        return HashText(string.Join("\n", rows.Select(row => row.Key + "|" + row.Value)));
    }
    private static object HealthSample(CaseResult item)
    {
        var media = item.Candidates.First(candidate => candidate.Status == "accepted");
        return new
        {
            item.TaskId, item.Prior503, item.Provider, item.ProviderTrackId, status = item.Status,
            identityAccepted = item.IdentityValidated, resolutionAccepted = item.ResolutionSucceeded,
            downloadAccepted = item.DownloadSucceeded, durationAccepted = item.DurationMatches,
            qualityAccepted = item.QualityAccepted, decodeIntegrity = item.FullDecodePassed ? "passed" : "not_passed",
            sha256 = media.Sha256, downloadedBytes = media.SizeBytes,
            item.ObservedAtUtc, item.Prior503Basis, item.ResolutionSucceeded, item.DownloadSucceeded, item.MediaValidated,
            actualDurationMs = media.Probe?.DurationMs, codec = media.Probe?.Codec, bitrateKbps = media.Probe?.BitrateKbps
        };
    }
    private static object CandidateHealthSample(CaseResult item)
    {
        var media = item.Candidates.Single(candidate => candidate.Status == "accepted");
        return new
        {
            item.TaskId, item.Provider, item.ProviderTrackId, media.ResolverId, status = item.Status,
            identityAccepted = item.IdentityValidated, resolutionAccepted = item.ResolutionSucceeded,
            downloadAccepted = item.DownloadSucceeded, durationAccepted = item.DurationMatches,
            qualityAccepted = item.QualityAccepted, decodeIntegrity = item.FullDecodePassed ? "passed" : "not_passed",
            sha256 = media.Sha256, downloadedBytes = media.SizeBytes,
            item.ExpectedUpdatedAtUtc, item.ExpectedIdentityHash, item.ExpectedArtistsChecked,
            item.OriginalProvider, item.OriginalProviderTrackId, item.ObservedAtUtc,
            media.HttpStatus, media.HttpStatusEvidence,
            actualDurationMs = media.Probe?.DurationMs, codec = media.Probe?.Codec, bitrateKbps = media.Probe?.BitrateKbps
        };
    }

    private static string CanonicalHash<T>(T value)
    {
        // Object/dictionary keys sorted ordinally, array order preserved, camelCase, compact UTF-8 JSON.
        // Actual IOptions values, including credentials, exist only in memory; only their SHA-256 is emitted.
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) WriteCanonical(writer, JsonSerializer.SerializeToElement(value, JsonOptions));
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)))).ToLowerInvariant();
    }
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(property.Name); WriteCanonical(writer, property.Value); }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        { writer.WriteStartArray(); foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item); writer.WriteEndArray(); }
        else value.WriteTo(writer);
    }
    private static string SourceHash(string repository)
    {
        var paths = new[] { "ShineMusicApi/ShineMusic.Api/Extensions/ModuleRegistrations.cs", "ShineMusicApi/ShineMusic.Api/Extensions/SourceDownloadOptionsBinding.cs",
            "ShineMusicApi/ShineMusic.Model/Options/SourceDownloadOptions.cs", "ShineMusicApi/ShineMusic.Service/Media/SourceDownload/NeteaseSourceProvider.cs",
            "ShineMusicApi/ShineMusic.Service/Media/SourceDownload/MiguSourceProvider.cs", "ShineMusicApi/ShineMusic.Service/Media/SourceDownload/HttpAudioUrlResolver.cs",
            "ShineMusicApi/ShineMusic.Service/Media/SourceDownload/PublicAudioHttpTransport.cs", "ShineMusicApi/ShineMusic.Service/Media/SourceDownload/QualityGate.cs",
            "ShineMusicApi/ShineMusic.Service/Media/MediaProcessingService.cs", "ShineMusicApi/ShineMusic.Service/Media/SourceDownload/SourceDownloadJob.cs",
            "ShineMusicApi/ShineMusic.Service/Media/SourceDownload/SourceDownloadRecoveryService.cs",
            "ShineMusicApi/ShineMusic.Api/Controllers/Admin/SourceDownloadController.cs", "ShineMusicApi/ShineMusic.Api/Extensions/ServiceCollectionExtensions.cs",
            "ShineMusicApi/ShineMusic.Api/Program.cs", "ShineMusicApi/ShineMusic.Common/Configuration/LocalInfrastructureConfigurationExtensions.cs",
            "ShineMusicApi/ShineMusic.Model/Options/TranscodingOptions.cs" };
        var identityAndSearch = new[] { "Media/SourceDownload/TrackIdentityMatcher.cs", "Media/SourceDownload/IMusicSourceProvider.cs",
            "SourceProviders/Engine/ProviderAccessService.cs", "SourceProviders/Engine/SearchAggregator.cs",
            "SourceProviders/Engine/ProviderRegistry.cs", "SourceProviders/Engine/ProviderOrchestrator.cs",
            "SourceProviders/Engine/ProviderRegistrationExtensions.cs", "SourceProviders/Engine/ProviderHealthTracker.cs" };
        var allPaths = paths.Concat(identityAndSearch.Select(path => "ShineMusicApi/ShineMusic.Service/" + path))
            .Concat(Directory.EnumerateFiles(Path.Combine(repository, "ShineMusicApi", "ShineMusic.Service", "Media", "SourceDownload"), "*SourceProvider.cs")
                .Select(path => Path.GetRelativePath(repository, path).Replace('\\', '/'))).Distinct(StringComparer.Ordinal);
        return CanonicalHash(allPaths.ToDictionary(path => path, path => FileHash(Path.Combine(repository, path)), StringComparer.Ordinal));
    }
    private static string FindExecutable(string configured)
    {
        var suffix = OperatingSystem.IsWindows() && string.IsNullOrEmpty(Path.GetExtension(configured)) ? ".exe" : "";
        if (File.Exists(configured)) return Path.GetFullPath(configured);
        if (File.Exists(configured + suffix)) return Path.GetFullPath(configured + suffix);
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(directory.Trim('"'), configured + suffix);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new ProbeFailure("configured_media_tool_missing");
    }
    private static async Task SaveNewAsync<T>(string path, T document)
    {
        var pending = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, document, JsonOptions);
            File.Move(pending, path, overwrite: false);
        }
        catch { if (File.Exists(pending)) File.Delete(pending); throw; }
    }
}

internal sealed class ProbeFailure(string code) : Exception { public string Code { get; } = code; }
internal sealed class Cli
{
    public string Output { get; set; } = "";
    public string Repository { get; set; } = "";
    public string ContentRoot { get; set; } = "";
    public string EnvironmentName { get; set; } = "";
    public string RuntimeDirectory { get; set; } = "";
    public string Target { get; set; } = "";
    public string? Samples { get; set; }
    public string? Manifest { get; set; }
    public string? Disposition { get; set; }
    public string? Controls { get; set; }
    public string? RuntimeEvidence { get; set; }
    public string? CandidateSelections { get; set; }
    public bool DiscoverCandidates { get; set; }
    public bool CandidateHealth { get; set; }
    public bool OriginalOnly { get; set; }
    public int SampleOffset { get; set; }
    public int SampleCount { get; set; } = 6;
    public int Rounds { get; set; } = 2;
    public bool ResolveOnly { get; set; }
    public bool DescribeRuntime { get; set; }
    public bool CheckEndpoints { get; set; }
    public static Cli Parse(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            var key = args[index];
            if (key is "--resolve-only" or "--describe-runtime" or "--check-configured-endpoints" or "--discover-candidates" or "--candidate-health" or "--original-only")
            { if (!flags.Add(key)) throw new ProbeFailure("duplicate_argument"); }
            else if (key is "--output" or "--repository" or "--content-root" or "--environment" or "--runtime-directory"
                     or "--target" or "--samples" or "--manifest" or "--disposition" or "--controls" or "--runtime-evidence" or "--rounds"
                     or "--candidate-selections" or "--sample-offset" or "--sample-count")
            { if (++index >= args.Length || !options.TryAdd(key, args[index])) throw new ProbeFailure("invalid_argument"); }
            else throw new ProbeFailure("unknown_argument");
        }
        string Required(string key) => options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new ProbeFailure("missing_argument");
        string? OptionalPath(string key) => options.TryGetValue(key, out var value) ? Path.GetFullPath(value) : null;
        var cli = new Cli
        {
            Output = Path.GetFullPath(Required("--output")), ContentRoot = Path.GetFullPath(Required("--content-root")),
            RuntimeDirectory = Path.GetFullPath(Required("--runtime-directory")), EnvironmentName = Required("--environment"),
            Target = Required("--target").Trim().TrimEnd('/'), Samples = OptionalPath("--samples"), Manifest = OptionalPath("--manifest"),
            Disposition = OptionalPath("--disposition"), Controls = OptionalPath("--controls"), RuntimeEvidence = OptionalPath("--runtime-evidence"),
            ResolveOnly = flags.Contains("--resolve-only"), DescribeRuntime = flags.Contains("--describe-runtime"), CheckEndpoints = flags.Contains("--check-configured-endpoints"),
            CandidateSelections = OptionalPath("--candidate-selections"), DiscoverCandidates = flags.Contains("--discover-candidates"),
            CandidateHealth = flags.Contains("--candidate-health"), OriginalOnly = flags.Contains("--original-only"),
            SampleOffset = options.TryGetValue("--sample-offset", out var offset) ? int.Parse(offset, CultureInfo.InvariantCulture) : 0,
            SampleCount = options.TryGetValue("--sample-count", out var count) ? int.Parse(count, CultureInfo.InvariantCulture) : 6,
            Rounds = options.TryGetValue("--rounds", out var rounds) ? int.Parse(rounds, CultureInfo.InvariantCulture) : 2
        };
        cli.Repository = OptionalPath("--repository") ?? Path.GetFullPath(Path.Combine(cli.ContentRoot, "..", ".."));
        if (cli.Rounds is < 1 or > 2 || !Regex.IsMatch(cli.EnvironmentName, "^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)
            || !Uri.TryCreate(cli.Target, UriKind.Absolute, out var target) || target.AbsolutePath != "/"
            || target.Scheme != "https" && !(target.Scheme == "http" && target.DnsSafeHost is "localhost" or "127.0.0.1" or "::1")
            || !string.IsNullOrEmpty(target.UserInfo) || !string.IsNullOrEmpty(target.Query) || !string.IsNullOrEmpty(target.Fragment)
            || !File.Exists(Path.Combine(cli.ContentRoot, "appsettings.json"))
            || !cli.DescribeRuntime && (cli.Manifest is null || cli.Disposition is null || (cli.CandidateHealth ? cli.CandidateSelections is null : cli.Samples is null))
            || cli.DescribeRuntime && (cli.DiscoverCandidates || cli.CandidateHealth)
            || cli.DiscoverCandidates && (cli.CandidateHealth || cli.ResolveOnly || cli.CheckEndpoints || cli.Controls is not null)
            || cli.CandidateHealth && (cli.Rounds != 2 || cli.ResolveOnly || cli.CheckEndpoints || cli.Controls is not null || cli.Samples is not null)
            || !cli.CandidateHealth && cli.CandidateSelections is not null
            || !cli.DiscoverCandidates && (cli.OriginalOnly || options.ContainsKey("--sample-offset") || options.ContainsKey("--sample-count"))
            || cli.SampleOffset is < 0 or > 374 || cli.SampleCount is < 1 or > 6)
            throw new ProbeFailure("invalid_arguments");
        return cli;
    }
}
internal sealed class SampleInput { public int SchemaVersion { get; set; } = 1; public List<Sample> Samples { get; set; } = []; }
internal sealed class Sample
{
    public string TaskId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Provider { get; set; } = "";
    public string ProviderTrackId { get; set; } = "";
    [JsonPropertyName("title")] public string ExpectedTitle { get; set; } = "";
    [JsonPropertyName("artists")] public List<string> ExpectedArtists { get; set; } = [];
    [JsonPropertyName("durationMs")] public long ExpectedDurationMs { get; set; }
    [JsonPropertyName("albumTitle")] public string? ExpectedAlbum { get; set; }
    public bool Prior503 { get; set; }
    public string? ExpectedUpdatedAtUtc { get; set; }
    [JsonIgnore] public string? SnapshotStatus { get; set; }
    public CandidateReference? Candidate { get; set; }
}
internal sealed class CandidateReference
{
    public string Provider { get; set; } = "";
    public string ProviderTrackId { get; set; } = "";
}
internal sealed class DiscoverySampleResult
{
    public string TaskId { get; set; } = "";
    public string? ExpectedUpdatedAtUtc { get; set; }
    public string Status { get; set; } = "not_started";
    public bool DiscoveryComplete { get; set; } = true;
    public List<DiscoveryOutcome> Outcomes { get; } = [];
    public List<Sample> AcceptedMatches { get; } = [];
    public List<Diagnostic> Diagnostics { get; } = [];
}
internal sealed class DiscoveryOutcome
{
    public string Provider { get; set; } = "";
    public string? ProviderTrackId { get; set; }
    public bool OriginalCandidate { get; set; }
    public string Status { get; set; } = "not_started";
    public bool IdentityAccepted { get; set; }
    public string? IdentityReason { get; set; }
    public int ExpectedArtistsChecked { get; set; }
    public string? TitleStatus { get; set; }
    public string? ArtistsStatus { get; set; }
    public string? AlbumStatus { get; set; }
    public string? DurationStatus { get; set; }
}
internal sealed class RuntimeEvidence
{
    public DateTimeOffset ObservedAtUtc { get; set; }
    public int ProcessId { get; set; }
    public DateTimeOffset ProcessStartedAtUtc { get; set; }
    public string ConfigurationHash { get; set; } = "";
    public string ConfigurationContextHash { get; set; } = "";
    public string TargetHash { get; set; } = "";
    public string SourceHash { get; set; } = "";
    public string Version { get; set; } = "";
    public string EnvironmentName { get; set; } = "";
    public string ContentRootHash { get; set; } = "";
    public bool EnvironmentMatchesRunningBackend { get; set; }
    public bool NetworkEgressMatchesRunningBackend { get; set; }
    public bool BuildSourceVerified { get; set; }
}
internal sealed record AssemblyBinding(string Name, string ProbeSha256, string? RuntimeSha256);
internal sealed class RuntimeDescription
{
    public bool Verified { get; set; }
    public string VerificationReason { get; set; } = "not_attested";
    public DateTimeOffset ObservedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? AttestedAtUtc { get; set; }
    public int? ProcessId { get; set; }
    public DateTimeOffset? ProcessStartedAtUtc { get; set; }
    public string? AttestationHash { get; set; }
    public string Version { get; set; } = "";
    public string ProbeVersion { get; set; } = "";
    public string EnvironmentName { get; set; } = "";
    public string ContentRootHash { get; set; } = "";
    public string TargetHash { get; set; } = "";
    public string EffectiveConfigHash { get; set; } = "";
    public string ConfigurationHash => EffectiveConfigHash;
    public string ConfigurationContextHash { get; set; } = "";
    public string RuntimeArtifactHash { get; set; } = "";
    public string SourceHash { get; set; } = "";
    public string ProbeSourceHash { get; set; } = "";
    public List<AssemblyBinding> Assemblies { get; set; } = [];
    public string EgressEnvironmentHash { get; set; } = "";
    public string FfmpegSha256 { get; set; } = "";
    public string FfprobeSha256 { get; set; } = "";
    public string WorkerMode { get; set; } = "";
    public int MaximumConcurrentDownloads { get; set; }
    public string[] TransportPolicy { get; } = ["production official named clients: default system proxy policy", "production third-party resolver/audio clients: UseProxy=false, UseCookies=false", "production Migu HTTPS: provider-owned curl with inherited environment"];
}
internal sealed class ProbeReport
{
    public int SchemaVersion { get; } = 1;
    public string Purpose { get; } = "source_download_resolver_diagnostics";
    public string ProbeKind { get; set; } = "source-download-resolver-diagnostics";
    public int SelectedSampleCount { get; set; }
    public int SampleOffset { get; set; }
    public bool DiscoveryCompleted { get; set; }
    public List<DiscoverySampleResult> Discovery { get; } = [];
    public bool CandidateHealthEvidencePassed { get; set; }
    public string? CandidateSelectionsHash { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset CompletedAtUtc { get; set; }
    public bool ResolveOnly { get; set; }
    public bool Cancelled { get; set; }
    public bool AcceptancePassed { get; set; }
    public bool HealthEvidencePassed { get; set; }
    public bool BindingsStable { get; set; }
    public string EffectiveConfigHash { get; set; } = "";
    public string ConfigurationHash => EffectiveConfigHash;
    public string TargetHash { get; set; } = "";
    public string ManifestSha256 { get; set; } = "";
    public string ManifestHash { get; set; } = "";
    public string RuntimeArtifactHash => Runtime.RuntimeArtifactHash;
    public string DispositionHash { get; set; } = "";
    public string SamplesHash { get; set; } = "";
    public string? ControlsHash { get; set; }
    public RuntimeDescription Runtime { get; set; } = new();
    public List<RoundResult> Rounds { get; } = [];
    public List<CaseResult> EndpointDiagnostics { get; } = [];
    public int HttpRequests { get; set; }
    public int TransferAttempts { get; set; }
    public long DownloadedBytes { get; set; }
    public bool TemporaryAudioDeleted { get; set; }
    public string? FatalError { get; set; }
    public string[] Limitations { get; } = ["No database/admin/import/publish writes. Temporary audio is deleted.", "Runtime environment equivalence uses fresh trusted operator attestation plus process and assembly checks; hashes alone cannot inspect another process's environment.", "PRIOR503 is validated against manifest category resolver_503; historical classification is separate from current HTTP diagnostics.", "HTTP status for provider-owned Migu curl resolve/download is unavailable; null never means HTTP 200.", "Bounded: up to 375 snapshot rows, six selected tasks per invocation, eight discovery metadata lookups per task, six search results per enabled provider, two media rounds, 120 seconds per task/case, four resolver candidates, 64 instrumented HTTP requests, 16 transfer operations, 64 MiB per file and 512 MiB total. Provider subprocess/retry operations are not individually instrumented; scratch output is checked every 100 ms and may overshoot before cancellation.", "Metadata identity, duration, quality and complete decoding do not prove recording identity or original lossless provenance.", "Configured endpoint diagnostics are resolve-only and excluded from health evidence. A circuit-open result makes no current upstream HTTP claim.", "Discovery accepts metadata matches only; every selected candidate still needs two complete media rounds and verified runtime before candidate-health.json. Legacy health.json separately requires at least two manifest PRIOR503 tasks. Neither health file is emitted for a failed or unverified run."];
}
internal sealed class RoundResult
{
    public int RoundId { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public List<CaseResult> Cases { get; } = [];
}
internal sealed class CaseResult
{
    public int RoundId { get; set; }
    public string TaskId { get; set; } = "";
    public string Provider { get; set; } = "";
    public string ProviderTrackId { get; set; } = "";
    public string OriginalProvider { get; set; } = "";
    public string OriginalProviderTrackId { get; set; } = "";
    public string? ExpectedUpdatedAtUtc { get; set; }
    public int ExpectedArtistsChecked { get; set; }
    public string SampleKind { get; set; } = "";
    public bool Prior503 { get; set; }
    public string? Prior503Basis => Prior503 ? "manifest_category_resolver_503" : null;
    public string TrackIdBinding { get; } = "operator_readonly_db_sample_input";
    public string ExpectedIdentityHash { get; set; } = "";
    public long ExpectedDurationMs { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset ObservedAtUtc { get; set; }
    private string stage = "not_started";
    private long stageStarted = Stopwatch.GetTimestamp();
    public Dictionary<string, long> StageDurationsMs { get; } = new(StringComparer.Ordinal);
    public string Stage
    {
        get => stage;
        set { FinishTiming(); stage = value; stageStarted = Stopwatch.GetTimestamp(); }
    }
    public void FinishTiming()
    {
        if (stage != "not_started") StageDurationsMs[stage] = StageDurationsMs.GetValueOrDefault(stage)
            + (long)Stopwatch.GetElapsedTime(stageStarted).TotalMilliseconds;
        stageStarted = Stopwatch.GetTimestamp();
    }
    public string Status { get; set; } = "not_started";
    public string? IdentityReason { get; set; }
    public bool IdentityValidated { get; set; }
    public bool ResolutionSucceeded { get; set; }
    public bool DownloadSucceeded { get; set; }
    public bool DurationMatches { get; set; }
    public bool QualityAccepted { get; set; }
    public bool FullDecodePassed { get; set; }
    public bool MediaValidated { get; set; }
    public long ElapsedMs { get; set; }
    public List<Diagnostic> Diagnostics { get; } = [];
    public List<OfficialResponse> OfficialResponses { get; } = [];
    public List<CandidateResult> Candidates { get; } = [];
}
internal sealed record Diagnostic(DateTimeOffset ObservedAtUtc, string EndpointId, string Stage, string Reason, int? HttpStatus, long ElapsedMs);
internal sealed record OfficialResponse(int? Code, int? Bitrate, bool HasUrl, bool HasTrialInfo);
internal sealed class CandidateResult
{
    public string ResolverId { get; set; } = "";
    public string DeclaredQuality { get; set; } = "";
    public string DeclaredContainer { get; set; } = "";
    public int? DeclaredBitrateKbps { get; set; }
    public string Status { get; set; } = "not_started";
    public int? HttpStatus { get; set; }
    public string HttpStatusEvidence { get; set; } = "not_observed";
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public ProbedMedia? Probe { get; set; }
    public bool DurationMatches { get; set; }
    public bool QualityAccepted { get; set; }
    public bool FullDecodePassed { get; set; }
    public long ElapsedMs { get; set; }
    public long MediaValidationElapsedMs { get; set; }
}
