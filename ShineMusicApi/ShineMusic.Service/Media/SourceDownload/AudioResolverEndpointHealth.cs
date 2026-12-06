using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;

namespace ShineMusic.Service.SourceDownload;

/// <summary>Thread-safe, in-process resolver circuits; register one shared singleton.</summary>
/// <remarks>
/// Snapshots HealthCheck.FailureThreshold, RecoverySeconds and MaxRecoverySeconds with the
/// same lower bounds as ProviderHealthTracker. HealthCheck.Enabled and IntervalMinutes
/// control the provider monitor; resolver recovery happens when a caller acquires a lease.
/// Only stable resolver IDs are retained. No URLs, timers or external state are used.
/// </remarks>
public sealed class AudioResolverEndpointHealth
{
    private enum Circuit
    {
        Closed,
        Open,
        HalfOpen,
    }

    private sealed class State
    {
        public readonly object Gate = new();
        public object Generation = new();
        public object? OpeningGeneration;
        public Circuit Circuit;
        public int ConsecutiveFailures;
        public long RecoverySeconds;
        public DateTimeOffset RetryAtUtc;
    }

    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _timeProvider;
    private readonly int _failureThreshold;
    private readonly long _recoverySeconds;
    private readonly long _maxRecoverySeconds;

    /// <summary>Creates resolver health state using the configured provider circuit parameters.</summary>
    public AudioResolverEndpointHealth(IOptions<SourceDownloadOptions> options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var healthCheck = options.Value.ProviderFramework.HealthCheck;
        _failureThreshold = Math.Max(1, healthCheck.FailureThreshold);
        _recoverySeconds = Math.Max(1, healthCheck.RecoverySeconds);
        _maxRecoverySeconds = Math.Max(_recoverySeconds, healthCheck.MaxRecoverySeconds);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Allows concurrent closed requests, or exactly one probe after an open circuit expires.</summary>
    /// <param name="resolverId">Stable resolver identity, compared with ordinal case insensitivity.</param>
    /// <param name="lease">The permitted request's lease; dispose it on every exit path.</param>
    /// <param name="retryAtUtc">
    /// The open circuit's UTC deadline when rejected. Null while another half-open probe is
    /// outstanding, because its completion time is unknown; also null on acquisition.
    /// </param>
    public bool TryAcquire(string resolverId, [NotNullWhen(true)] out Lease? lease, out DateTimeOffset? retryAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolverId);
        var state = _states.GetOrAdd(resolverId, static _ => new State());
        lock (state.Gate)
        {
            lease = null;
            retryAtUtc = null;
            if (state.Circuit == Circuit.HalfOpen)
                return false;

            if (state.Circuit == Circuit.Open)
            {
                if (_timeProvider.GetUtcNow() < state.RetryAtUtc)
                {
                    retryAtUtc = state.RetryAtUtc;
                    return false;
                }

                state.Circuit = Circuit.HalfOpen;
                state.OpeningGeneration = null;
                state.Generation = new object();
            }

            var generation = state.Generation;
            var isProbe = state.Circuit == Circuit.HalfOpen;
            lease = new Lease((succeeded, retryAt) => Complete(state, generation, isProbe, succeeded, retryAt));
            return true;
        }
    }

    private void Complete(State state, object generation, bool isProbe, bool? succeeded, DateTimeOffset? retryAtUtc)
    {
        lock (state.Gate)
        {
            // Outstanding requests from the same outage may extend its server deadline.
            // Once a recovery probe starts, earlier generations cannot affect that cycle.
            if (!ReferenceEquals(state.Generation, generation))
            {
                if (succeeded is false && state.Circuit == Circuit.Open
                    && ReferenceEquals(state.OpeningGeneration, generation)
                    && retryAtUtc is { } later && later > state.RetryAtUtc)
                    state.RetryAtUtc = later.ToUniversalTime();
                return;
            }

            if (succeeded is true)
            {
                state.ConsecutiveFailures = 0;
                if (isProbe)
                {
                    state.Circuit = Circuit.Closed;
                    state.RecoverySeconds = 0;
                    state.RetryAtUtc = default;
                    state.Generation = new object();
                }
                return;
            }

            // Closed disposal is neutral (for example, ordinary caller cancellation).
            if (succeeded is null && !isProbe)
                return;

            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            if (isProbe)
            {
                // An abandoned probe must release exclusivity without a tight retry loop.
                Open(state, now, retryAtUtc, escalate: true);
            }
            else if (++state.ConsecutiveFailures >= _failureThreshold || retryAtUtc > now)
            {
                Open(state, now, retryAtUtc, escalate: false);
            }
        }
    }

    private void Open(State state, DateTimeOffset now, DateTimeOffset? retryAtUtc, bool escalate)
    {
        // Configured seconds are int-sized; doubling in long cannot overflow.
        state.RecoverySeconds = escalate
            ? Math.Min(_maxRecoverySeconds, Math.Max(_recoverySeconds, state.RecoverySeconds) * 2)
            : _recoverySeconds;
        var cooldown = TimeSpan.FromSeconds(state.RecoverySeconds);
        var deadline = DateTimeOffset.MaxValue - now < cooldown ? DateTimeOffset.MaxValue : now + cooldown;

        // Server Retry-After is a minimum, even beyond the local backoff cap. Honor every
        // future representable deadline in full and normalize it to UTC; never truncate it.
        if (retryAtUtc is { } serverDeadline && serverDeadline > deadline)
            deadline = serverDeadline.ToUniversalTime();

        state.Circuit = Circuit.Open;
        state.RetryAtUtc = deadline;
        state.OpeningGeneration = state.Generation;
        state.Generation = new object();
    }

    /// <summary>A single permitted request or recovery probe; its first outcome wins.</summary>
    public sealed class Lease : IDisposable
    {
        private Action<bool?, DateTimeOffset?>? _complete;

        internal Lease(Action<bool?, DateTimeOffset?> complete)
        {
            _complete = complete;
        }

        /// <summary>Records success or a nonretryable response; a successful probe closes its circuit.</summary>
        public void Succeed() => Complete(true, null);

        /// <summary>Records a retryable failure, optionally enforcing the server's UTC retry deadline.</summary>
        /// <remarks>
        /// A future deadline opens immediately, including below the failure threshold. Past
        /// deadlines are ignored. Server deadlines are not capped by MaxRecoverySeconds.
        /// </remarks>
        public void Fail(DateTimeOffset? retryAtUtc = null) => Complete(false, retryAtUtc);

        /// <summary>Leaves closed requests neutral; an unfinished probe reopens with increased cooldown.</summary>
        public void Dispose()
        {
            Complete(null, null);
            GC.SuppressFinalize(this);
        }

        private void Complete(bool? succeeded, DateTimeOffset? retryAtUtc) =>
            Interlocked.Exchange(ref _complete, null)?.Invoke(succeeded, retryAtUtc);
    }
}
