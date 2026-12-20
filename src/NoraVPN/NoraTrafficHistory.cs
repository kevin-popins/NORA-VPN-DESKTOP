#if WINDOWS
using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nvp;

internal sealed record NoraTrafficSession(string ProfileName, DateTimeOffset EndedAt,
    long DurationSeconds, long UplinkBytes, long DownlinkBytes);

internal sealed class NoraTrafficHistory
{
    private const int Limit = 10;
    private const int MaximumFileBytes = 64 * 1024;
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true,
        WriteIndented = true, MaxDepth = 12
    };
    private static readonly Regex Address = new(@"\b(?:\d{1,3}\.){3}\d{1,3}\b|\b(?:[a-z0-9-]+\.)+[a-z]{2,}\b|(?:[0-9a-f]{1,4}:){2,}[0-9a-f]{1,4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex OpaqueKey = new(@"\A(?=[a-z0-9_+/=-]{32,}\z)(?=.*[0-9+/=_-]).*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly List<SavedSession> _records = [];
    private PendingSession? _active;
    private DateTimeOffset _lastSavedAt;
    private bool _dirty;

    private NoraTrafficHistory(string directory, Func<DateTimeOffset>? utcNow)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return;
        try { _path = Path.Combine(Path.GetFullPath(directory), "traffic-history.json"); }
        catch (Exception exception) when (IsStorageFailure(exception)) { return; }
        LoadAndRecover();
    }

    internal static NoraTrafficHistory Open(string directory, Func<DateTimeOffset>? utcNow = null) => new(directory, utcNow);

    internal IReadOnlyList<NoraTrafficSession> Records
    {
        get
        {
            lock (_gate)
            {
                var renamed = false;
                foreach (var record in _records)
                {
                    var safe = SafeName(record.ProfileName, record.Protected);
                    if (safe == record.ProfileName) continue;
                    record.ProfileName = safe;
                    _dirty = true;
                    renamed = true;
                }
                if (renamed) Persist();
                return _records.Select(record => new NoraTrafficSession(record.ProfileName, record.EndedAt,
                    record.DurationSeconds, record.UplinkBytes, record.DownlinkBytes)).ToArray();
            }
        }
    }

    // Call only after a connection has succeeded, never for a connection attempt.
    internal void Begin(string profileName, bool protectedProfile)
    {
        lock (_gate)
        {
            if (_active is not null) return;
            _active = new PendingSession
            {
                Id = Guid.NewGuid().ToString("N"), ProfileName = SafeName(profileName, protectedProfile),
                Protected = protectedProfile, UpdatedAt = Now()
            };
            _dirty = true;
            Persist();
        }
    }

    internal void Checkpoint(TimeSpan elapsed, long up, long down)
    {
        lock (_gate)
        {
            if (_active is null) { Persist(); return; }
            var firstSample = !_active.HasSample;
            Update(elapsed, up, down);
            _active.HasSample = true;
            _dirty = true;
            if (firstSample || Now() < _lastSavedAt || Now() - _lastSavedAt >= CheckpointInterval) Persist();
        }
    }

    internal void Complete(TimeSpan elapsed, long up, long down)
    {
        lock (_gate)
        {
            if (_active is not null)
            {
                Update(elapsed, up, down);
                AddCompleted(_active);
                _active = null;
                _dirty = true;
            }
            Persist();
        }
    }

    private void Update(TimeSpan elapsed, long up, long down)
    {
        if (_active is null) return;
        _active.DurationSeconds = Math.Max(_active.DurationSeconds, Math.Max(0, elapsed.Ticks / TimeSpan.TicksPerSecond));
        _active.UplinkBytes = Math.Max(_active.UplinkBytes, Math.Max(0, up));
        _active.DownlinkBytes = Math.Max(_active.DownlinkBytes, Math.Max(0, down));
        var now = Now();
        if (now > _active.UpdatedAt) _active.UpdatedAt = now;
    }

    private void AddCompleted(PendingSession pending)
    {
        if (_records.Any(record => record.Id == pending.Id)) return;
        _records.Insert(0, new SavedSession
        {
            Id = pending.Id, ProfileName = SafeName(pending.ProfileName, pending.Protected), Protected = pending.Protected,
            EndedAt = pending.UpdatedAt.ToUniversalTime(), DurationSeconds = Math.Max(0, pending.DurationSeconds),
            UplinkBytes = Math.Max(0, pending.UplinkBytes), DownlinkBytes = Math.Max(0, pending.DownlinkBytes)
        });
        if (_records.Count > Limit) _records.RemoveRange(Limit, _records.Count - Limit);
    }

    private void LoadAndRecover()
    {
        try
        {
            if (_path is null || !File.Exists(_path) || (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(_path).Length > MaximumFileBytes) return;
            var saved = JsonSerializer.Deserialize<Envelope>(File.ReadAllText(_path), JsonOptions);
            if (saved is null || saved.Version != 1) return;
            foreach (var record in (saved.Records ?? []).Take(Limit))
            {
                if (record is null || !Guid.TryParseExact(record.Id, "N", out _) || record.EndedAt == default || _records.Any(existing => existing.Id == record.Id)) { _dirty = true; continue; }
                var name = SafeName(record.ProfileName, record.Protected);
                if (name != record.ProfileName || record.DurationSeconds < 0 || record.UplinkBytes < 0 || record.DownlinkBytes < 0) _dirty = true;
                record.ProfileName = name;
                record.EndedAt = record.EndedAt.ToUniversalTime();
                record.DurationSeconds = Math.Max(0, record.DurationSeconds);
                record.UplinkBytes = Math.Max(0, record.UplinkBytes);
                record.DownlinkBytes = Math.Max(0, record.DownlinkBytes);
                _records.Add(record);
            }
            if (saved.Records?.Count > Limit) _dirty = true;
            if (saved.Active is { } pending && Guid.TryParseExact(pending.Id, "N", out _) && pending.UpdatedAt != default)
            {
                // Recovery ends at the persisted checkpoint, not at restart.
                AddCompleted(pending);
                _dirty = true;
            }
            else if (saved.Active is not null) _dirty = true;
            Persist();
        }
        catch (Exception exception) when (IsStorageFailure(exception)) { }
    }

    private void Persist()
    {
        if (!_dirty || _path is null) return;
        string? temporary = null;
        try
        {
            if (File.Exists(_path) && (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0) return;
            if (_active is not null) _active.ProfileName = SafeName(_active.ProfileName, _active.Protected);
            foreach (var record in _records) record.ProfileName = SafeName(record.ProfileName, record.Protected);
            var payload = JsonSerializer.SerializeToUtf8Bytes(new Envelope { Records = _records, Active = _active }, JsonOptions);
            if (payload.Length > MaximumFileBytes) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            _dirty = false;
            _lastSavedAt = Now();
        }
        catch (Exception exception) when (IsStorageFailure(exception)) { }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); } catch (Exception exception) when (IsStorageFailure(exception)) { }
        }
    }

    private static string SafeName(string? value, bool protectedProfile)
    {
        var fallback = protectedProfile ? NoraProtectedDisplay.FallbackLabel : "NORA VPN";
        try
        {
            var original = value?.Trim() ?? "";
            if (original.Length is 0 or > 512) return fallback;
            var safe = NoraLogStore.Sanitize(original);
            if (safe != original || safe.Contains("://", StringComparison.Ordinal) || safe.Contains("::", StringComparison.Ordinal) ||
                safe.Contains('\\') || safe.StartsWith('/') || Address.IsMatch(safe) || OpaqueKey.IsMatch(safe)) return fallback;
            return string.Concat(safe.EnumerateRunes().Take(80).Select(rune => rune.ToString()));
        }
        catch { return fallback; }
    }

    private DateTimeOffset Now() => _utcNow().ToUniversalTime();
    private static bool IsStorageFailure(Exception exception)
        => exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException or JsonException;

    private sealed class Envelope
    {
        public int Version { get; set; } = 1;
        public List<SavedSession>? Records { get; set; } = [];
        public PendingSession? Active { get; set; }
    }
    private sealed class SavedSession
    {
        public string Id { get; set; } = "";
        public string ProfileName { get; set; } = "";
        public bool Protected { get; set; }
        public DateTimeOffset EndedAt { get; set; }
        public long DurationSeconds { get; set; }
        public long UplinkBytes { get; set; }
        public long DownlinkBytes { get; set; }
    }
    private sealed class PendingSession
    {
        public string Id { get; set; } = "";
        public string ProfileName { get; set; } = "";
        public bool Protected { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public long DurationSeconds { get; set; }
        public long UplinkBytes { get; set; }
        public long DownlinkBytes { get; set; }
        public bool HasSample { get; set; }
    }
}
#endif
