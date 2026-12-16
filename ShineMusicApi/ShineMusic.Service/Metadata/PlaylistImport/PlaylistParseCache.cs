namespace ShineMusic.Service.PlaylistImport;

/// <summary>Bounded, user-scoped playlist snapshots with fifteen minute retention.</summary>
public sealed class PlaylistParseCache : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
    private readonly object _sync = new();
    private readonly Dictionary<(Guid UserId, string Url), Entry> _entries = new();
    private readonly LinkedList<Entry> _oldest = new();
    private readonly Dictionary<Guid, LinkedList<Entry>> _users = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _cleanupTimer;
    private readonly int _maxEntries;
    private readonly int _maxEntriesPerUser;
    private readonly int _maxTracks;
    private readonly int _maxTracksPerUser;
    private int _trackCount;
    private readonly Dictionary<Guid, int> _userTrackCounts = new();
    private bool _disposed;

    public PlaylistParseCache() : this(TimeProvider.System, 128, 8, 100_000, 20_000) { }

    internal PlaylistParseCache(TimeProvider clock, int maxEntries, int maxEntriesPerUser,
        int maxTracks, int maxTracksPerUser)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntriesPerUser);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTracks);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTracksPerUser);
        _clock = clock;
        _maxEntries = maxEntries;
        _maxEntriesPerUser = maxEntriesPerUser;
        _maxTracks = maxTracks;
        _maxTracksPerUser = maxTracksPerUser;
        _cleanupTimer = clock.CreateTimer(_ => RemoveExpired(), null, CleanupInterval, CleanupInterval);
    }

    /// <summary>Stores the latest snapshot, evicting the oldest snapshots within both budgets.</summary>
    public void Set(Guid userId, string url, string platform, ParsedPlaylist playlist)
    {
        var key = (userId, Normalize(url));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(key, out var previous)) Remove(previous);
            // An oversized result remains available to the current request, but is not retained.
            if (playlist.Tracks.Count > Math.Min(_maxTracks, _maxTracksPerUser)) return;

            var entry = new Entry(key, playlist, platform, _clock.GetUtcNow().Add(Ttl));
            _entries.Add(key, entry);
            entry.GlobalNode = _oldest.AddLast(entry);
            if (!_users.TryGetValue(userId, out var userEntries))
                _users.Add(userId, userEntries = new LinkedList<Entry>());
            entry.UserNode = userEntries.AddLast(entry);
            _trackCount += playlist.Tracks.Count;
            _userTrackCounts[userId] = _userTrackCounts.GetValueOrDefault(userId) + playlist.Tracks.Count;

            while (userEntries.Count > _maxEntriesPerUser || _userTrackCounts.GetValueOrDefault(userId) > _maxTracksPerUser)
                Remove(userEntries.First!.Value);
            while (_entries.Count > _maxEntries || _trackCount > _maxTracks)
                Remove(_oldest.First!.Value);
        }
    }

    public bool TryGet(Guid userId, string url, out ParsedPlaylist playlist, out string platform)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue((userId, Normalize(url)), out var entry))
            {
                if (entry.ExpiresAtUtc > _clock.GetUtcNow())
                {
                    playlist = entry.Playlist;
                    platform = entry.Platform;
                    return true;
                }
                Remove(entry);
            }
        }
        playlist = null!;
        platform = string.Empty;
        return false;
    }

    private void RemoveExpired()
    {
        lock (_sync)
        {
            if (_disposed) return;
            var now = _clock.GetUtcNow();
            for (var node = _oldest.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.ExpiresAtUtc <= now) Remove(node.Value);
                node = next;
            }
        }
    }

    // Every removal holds the same lock as replacement, so an old expiry cannot remove a new snapshot.
    private void Remove(Entry entry)
    {
        _entries.Remove(entry.Key);
        _oldest.Remove(entry.GlobalNode!);
        var userId = entry.Key.UserId;
        var userEntries = _users[userId];
        userEntries.Remove(entry.UserNode!);
        _trackCount -= entry.Playlist.Tracks.Count;
        var userTracks = _userTrackCounts[userId] - entry.Playlist.Tracks.Count;
        if (userEntries.Count == 0)
        {
            _users.Remove(userId);
            _userTrackCounts.Remove(userId);
        }
        else _userTrackCounts[userId] = userTracks;
    }

    private static string Normalize(string url) => url.Trim();

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _entries.Clear();
            _oldest.Clear();
            _users.Clear();
            _userTrackCounts.Clear();
            _trackCount = 0;
        }
        _cleanupTimer.Dispose();
    }

    private sealed class Entry((Guid UserId, string Url) key, ParsedPlaylist playlist, string platform, DateTimeOffset expiresAtUtc)
    {
        public (Guid UserId, string Url) Key { get; } = key;
        public ParsedPlaylist Playlist { get; } = playlist;
        public string Platform { get; } = platform;
        public DateTimeOffset ExpiresAtUtc { get; } = expiresAtUtc;
        public LinkedListNode<Entry>? GlobalNode { get; set; }
        public LinkedListNode<Entry>? UserNode { get; set; }
    }
}
