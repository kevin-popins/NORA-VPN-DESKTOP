#if WINDOWS
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace Nvp;

internal static class NoraApplicationIdentity
{
    internal static string FullVersion
    {
        get
        {
            var assembly = typeof(NoraApplicationIdentity).Assembly;
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Trim() is { Length: > 0 } informational
                ? informational
                : assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? assembly.GetName().Version?.ToString() ?? "unknown";
        }
    }

    internal static string CurrentVersion => FullVersion.Split('+', 2)[0];
}

// Strictly named journal files and the one known regular legacy nora.log count
// toward retention. Legacy text is never ingested. No app data root is inferred.
internal sealed class NoraLogStore
{
    internal const long MaximumBytes = 25_000_000;
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private const int DefaultSegmentBytes = 1024 * 1024;
    private const int MaximumLineBytes = 16 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly Regex FileName = new(@"^nora-journal-(?<hour>\d{8}T\d{2})-(?<sequence>\d{20})-[a-f0-9]{32}\.log$", RegexOptions.CultureInvariant);
    private static readonly Regex Links = new(@"\b(?:https?|krot|vless|vmess|trojan|ss|ssr|happ|wireguard|wg|nora)://[^\s<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Secrets = new(@"[""']?\b(password|passwd|server[_-]?password|token|access[_-]?token|private[_-]?key|public[_-]?key|session[_-]?key|credential(?:[_-]?(?:key|id|name))?|resume[_-]?ticket|short[_-]?id|premium[_-]?code|uuid|user(?:[_-]?(?:id|name))?|id|key|psk|preshared[_-]?key|secret)[""']?\s*[:=]\s*(?:""(?:\\.|[^""\\])*(?:""|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s;,}\]]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Authorization = new(@"[""']?\b(authorization|proxy-authorization)[""']?\s*[:=]\s*[""']?(?:(?:Bearer|Basic)\s+)?[^\s;,]+|\bBearer\s+[^\s;,]+|\bcookie\s*[:=].*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex UserPath = new(@"\b[A-Z]:\\Users\\[^\\\r\n]+|/home/[^/\r\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly long _maximumBytes;
    private readonly int _segmentBytes;
    private string? _currentPath;
    private DateTimeOffset _currentHour;
    private long _currentLength;
    private long _knownBytes;
    private long _nextSequence = 1;
    private DateTimeOffset _lastMaintenance;
    private DateTimeOffset _nextExpiry = DateTimeOffset.MaxValue;
    private bool _maintenanceValid;

    private NoraLogStore(string directory, Func<DateTimeOffset>? utcNow, long maximumBytes, int segmentBytes)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) throw new ArgumentException("An explicit absolute journal directory is required.");
        if (maximumBytes is < 4096 or > MaximumBytes || segmentBytes < 1024 || segmentBytes > DefaultSegmentBytes || segmentBytes > maximumBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        DirectoryPath = Path.GetFullPath(directory);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _maximumBytes = maximumBytes;
        _segmentBytes = segmentBytes;
    }

    internal string DirectoryPath { get; }

    internal static NoraLogStore? TryOpen(string directory, Func<DateTimeOffset>? utcNow = null,
        long maximumBytes = MaximumBytes, int segmentBytes = DefaultSegmentBytes)
    {
        try
        {
            var store = new NoraLogStore(directory, utcNow, maximumBytes, segmentBytes);
            Directory.CreateDirectory(store.DirectoryPath);
            return store.Prune(store.Now(), 0) ? store : null;
        }
        catch (Exception exception) when (IsFileFailure(exception)) { return null; }
    }

    internal bool Append(string message)
    {
        lock (_gate)
        {
            try
            {
                var now = Now();
                var hour = Hour(now);
                var timestamp = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
                var line = $"[{timestamp}] {Sanitize(message)}";
                var payload = Utf8.GetBytes(FitUtf8(line, Math.Min(MaximumLineBytes, _segmentBytes - 1)) + "\n");
                if (!Prune(now, payload.Length, force: false)) return false;
                // Pruning may have removed the active segment. Decide its mode
                // only afterwards; Open must never recreate an evicted old path.
                var newSegment = _currentPath is null || _currentHour != hour || _currentLength + payload.Length > _segmentBytes;
                if (newSegment)
                {
                    var name = "nora-journal-" + hour.ToString("yyyyMMdd'T'HH", CultureInfo.InvariantCulture) + "-" +
                        (_nextSequence++).ToString("D20", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".log";
                    _currentPath = Path.Combine(DirectoryPath, name);
                    _currentHour = hour;
                    _currentLength = 0;
                }
                using var stream = new FileStream(_currentPath!, newSegment ? FileMode.CreateNew : FileMode.Open, FileAccess.Write, FileShare.Read);
                if (stream.Length != _currentLength) throw new IOException("Journal segment changed outside its writer.");
                stream.Seek(0, SeekOrigin.End);
                stream.Write(payload);
                stream.Flush();
                _currentLength += payload.Length;
                _knownBytes += payload.Length;
                var writtenAt = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
                if (Expiry(writtenAt) < _nextExpiry) _nextExpiry = Expiry(writtenAt);
                return true;
            }
            catch (Exception exception) when (IsFileFailure(exception)) { InvalidateCurrent(); _maintenanceValid = false; return false; }
        }
    }

    internal IReadOnlyList<string> ReadRecent(int maximumLines = 400)
    {
        maximumLines = Math.Clamp(maximumLines, 0, 10_000);
        if (maximumLines == 0) return [];
        try
        {
            var now = Now();
            var recent = new LinkedList<string>();
            foreach (var file in Snapshot(now).Reverse())
            {
                var tail = ReadWindowLines(file, now).TakeLast(maximumLines - recent.Count).ToArray();
                for (var index = tail.Length - 1; index >= 0; index--) recent.AddFirst(Sanitize(tail[index]));
                if (recent.Count >= maximumLines) break;
            }
            return recent.ToArray();
        }
        catch (Exception exception) when (IsFileFailure(exception)) { return []; }
    }

    internal string ReadAllSafeExport(string? additionalReport = null)
    {
        var now = Now();
        var header = $"NORA VPN {FitUtf8(Sanitize(NoraApplicationIdentity.FullVersion), 256)}\nExported UTC: {now:O}\nJournal retention: up to 168 hours / 25 MB.\n";
        var report = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(additionalReport))
        {
            report.Append("\nDiagnostic report:\n");
            foreach (var line in additionalReport[..Math.Min(additionalReport.Length, 65_536)].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                report.AppendLine(Sanitize(line));
        }
        var reportText = FitUtf8(report.ToString(), (int)Math.Min(256 * 1024, _maximumBytes / 4));
        var prefix = header + reportText + "\nJournal:\n";
        var available = _maximumBytes - Utf8.GetByteCount(prefix);
        var lines = new Queue<(string Text, int Bytes)>();
        long bytes = 0;
        try
        {
            // Snapshot/pruning owns the lock, not the potentially 25 MB of
            // reads and regex work. Each source segment is read separately.
            foreach (var file in Snapshot(now))
            foreach (var raw in ReadWindowLines(file, now))
            {
                // Reapply current protection: a provider may protect an
                // endpoint after an earlier unprotected entry was stored.
                var text = KeepNewestText(Sanitize(raw), (int)available - 1) + "\n";
                var count = Utf8.GetByteCount(text);
                lines.Enqueue((text, count));
                bytes += count;
                while (bytes > available && lines.Count > 0) bytes -= lines.Dequeue().Bytes;
            }
        }
        catch (Exception exception) when (IsFileFailure(exception)) { }
        var export = new StringBuilder(prefix);
        foreach (var line in lines) export.Append(line.Text);
        return export.ToString();
    }

    internal bool TryExportTo(string destination, string? additionalReport = null)
    {
        string? temporary = null;
        try
        {
            if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathFullyQualified(destination)) return false;
            var target = Path.GetFullPath(destination);
            var journal = DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(target, journal, StringComparison.OrdinalIgnoreCase) || target.StartsWith(journal + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            var parent = Path.GetDirectoryName(target);
            if (parent is null || !Directory.Exists(parent)) return false;
            temporary = Path.Combine(parent, ".nora-export-" + Guid.NewGuid().ToString("N") + ".tmp");
            WriteBoundedExport(temporary, ReadAllSafeExport(additionalReport), Path.GetExtension(target).Equals(".zip", StringComparison.OrdinalIgnoreCase), _maximumBytes);
            File.Move(temporary, target, overwrite: true);
            return true;
        }
        catch (Exception exception) when (IsFileFailure(exception)) { return false; }
        finally { if (temporary is not null) TryDelete(temporary); }
    }

    internal bool Clear()
    {
        lock (_gate)
        {
            try
            {
                InvalidateCurrent();
                _maintenanceValid = false;
                var cleared = true;
                foreach (var file in Segments()) cleared &= TryDelete(file.Path);
                return cleared;
            }
            catch (Exception exception) when (IsFileFailure(exception)) { return false; }
        }
    }

    internal static void WriteExportPayload(string path, string sanitizedText, bool zip)
        => WriteBoundedExport(path, sanitizedText, zip, MaximumBytes);

    private static void WriteBoundedExport(string path, string sanitizedText, bool zip, long maximumBytes)
    {
        if (!zip)
        {
            File.WriteAllText(path, LimitExportText(sanitizedText, (int)maximumBytes), Utf8);
            return;
        }
        var budget = (int)maximumBytes;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            WriteZip(path, LimitExportText(sanitizedText, budget), System.IO.Compression.CompressionLevel.Optimal);
            var size = new FileInfo(path).Length;
            if (size <= maximumBytes) return;
            budget -= (int)(size - maximumBytes) + 1024;
            if (budget <= 0) break;
        }
        // A single uncompressed entry has fixed small container overhead. This
        // fallback also covers an unexpectedly expanding compression stream.
        WriteZip(path, LimitExportText(sanitizedText, (int)maximumBytes - 1024), System.IO.Compression.CompressionLevel.NoCompression);
        if (new FileInfo(path).Length > maximumBytes)
        {
            TryDelete(path);
            throw new IOException("Journal archive exceeded its byte limit.");
        }
    }

    private static void WriteZip(string path, string text, System.IO.Compression.CompressionLevel compression)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create);
        var entry = archive.CreateEntry("nora-journal.txt", compression);
        using var writer = new StreamWriter(entry.Open(), Utf8);
        writer.Write(text);
    }

    internal static string Sanitize(string? value)
    {
        try
        {
            var input = value ?? "";
            if (input.Length > 65_536) input = input[..65_536];
            // Handle quoted/multiword values before the existing single-token
            // redactor; otherwise it could leave the tail of a quoted secret.
            var safe = input.Replace('\r', ' ').Replace('\n', ' ');
            safe = Links.Replace(safe, "<redacted-link>");
            safe = Secrets.Replace(safe, match => match.Groups[1].Value + "=<redacted>");
            safe = Authorization.Replace(safe, "authorization=<redacted>");
            safe = UserPath.Replace(safe, "%USERPROFILE%");
            safe = NoraProtectedDisplay.SanitizeLog(safe);
            safe = new string(safe.Where(character => !char.IsControl(character) || character == '\t').ToArray());
            return FitUtf8(safe.Trim().TrimStart('\uFEFF'), MaximumLineBytes);
        }
        catch { return "<redacted log entry>"; }
    }

    private bool Prune(DateTimeOffset now, int incomingBytes, bool force = true)
    {
        if (!force && _maintenanceValid && now >= _lastMaintenance && now - _lastMaintenance < TimeSpan.FromMinutes(1) &&
            now <= _nextExpiry && _knownBytes + incomingBytes <= _maximumBytes) return true;
        _maintenanceValid = false;
        var files = Segments().ToList();
        _nextSequence = Math.Max(_nextSequence, files.Select(file => file.Sequence).DefaultIfEmpty(0).Max() + 1);
        var cutoff = now - Retention;
        var nextExpiry = DateTimeOffset.MaxValue;
        var pruned = true;
        foreach (var original in files.ToArray())
        {
            var file = original;
            if (!file.Legacy && file.Length == 0)
            {
                if (DeleteSegment(file)) files.Remove(file);
                continue;
            }
            if (file.Legacy)
            {
                if (file.Hour < cutoff)
                {
                    if (DeleteSegment(file)) files.Remove(file);
                    else pruned = false;
                }
                else if (Expiry(file.Hour) < nextExpiry) nextExpiry = Expiry(file.Hour);
                continue;
            }
            if (file.Hour <= Hour(cutoff) && file.Length <= MaximumBytes)
            {
                if (!CompactExpired(file, cutoff, out var compacted, out var expiry)) { pruned = false; continue; }
                files.Remove(file);
                if (compacted is null) continue;
                file = compacted;
                files.Add(file);
                if (expiry < nextExpiry) nextExpiry = expiry;
            }
            else if (Expiry(file.Hour) < nextExpiry) nextExpiry = Expiry(file.Hour);
        }
        files = files.OrderBy(file => file.Hour).ThenBy(file => file.Sequence).ToList();
        var total = files.Sum(file => file.Length);
        foreach (var file in files.ToArray())
        {
            if (total + incomingBytes <= _maximumBytes) break;
            if (!DeleteSegment(file)) continue;
            files.Remove(file);
            total -= file.Length;
        }
        _knownBytes = total;
        _lastMaintenance = now;
        _nextExpiry = nextExpiry;
        _maintenanceValid = pruned && total + incomingBytes <= _maximumBytes;
        return _maintenanceValid;
    }

    private Segment[] Snapshot(DateTimeOffset now)
    {
        lock (_gate)
        {
            Prune(now, 0);
            return Segments().Where(file => !file.Legacy).ToArray();
        }
    }

    private bool CompactExpired(Segment file, DateTimeOffset cutoff, out Segment? compacted, out DateTimeOffset nextExpiry)
    {
        compacted = file;
        nextExpiry = DateTimeOffset.MaxValue;
        string? temporary = null;
        try
        {
            var bytes = ReadSegmentBytes(file);
            using var retained = new MemoryStream(bytes.Length);
            var start = 0;
            var changed = false;
            for (var index = 0; index < bytes.Length; index++)
            {
                if (bytes[index] != (byte)'\n') continue;
                var line = Utf8.GetString(bytes, start, index - start);
                var dated = TryRecordTime(line, out var timestamp);
                if (dated && timestamp < cutoff) changed = true;
                else
                {
                    retained.Write(bytes, start, index - start + 1);
                    if (dated && Expiry(timestamp) < nextExpiry) nextExpiry = Expiry(timestamp);
                }
                start = index + 1;
            }
            // A torn final write is not promoted into a complete record.
            retained.Write(bytes, start, bytes.Length - start);
            if (!changed) return true;
            if (retained.Length == 0)
            {
                if (!DeleteSegment(file)) return false;
                compacted = null;
                return true;
            }
            temporary = Path.Combine(DirectoryPath, ".nora-compact-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                retained.Position = 0;
                retained.CopyTo(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file.Path, overwrite: true);
            if (string.Equals(_currentPath, file.Path, StringComparison.OrdinalIgnoreCase)) InvalidateCurrent();
            compacted = file with { Length = retained.Length };
            return true;
        }
        catch (Exception exception) when (IsFileFailure(exception)) { return false; }
        finally { if (temporary is not null) TryDelete(temporary); }
    }

    private bool DeleteSegment(Segment file)
    {
        if (!TryDelete(file.Path)) return false;
        if (string.Equals(_currentPath, file.Path, StringComparison.OrdinalIgnoreCase)) InvalidateCurrent();
        return true;
    }

    private void InvalidateCurrent() { _currentPath = null; _currentLength = 0; }

    private IEnumerable<Segment> Segments()
    {
        if (!Directory.Exists(DirectoryPath)) return [];
        var files = new List<Segment>();
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "nora-journal-*.log", SearchOption.TopDirectoryOnly))
        {
            var match = FileName.Match(Path.GetFileName(path));
            if (!match.Success || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                !DateTimeOffset.TryParseExact(match.Groups["hour"].Value, "yyyyMMdd'T'HH", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var hour) ||
                !long.TryParse(match.Groups["sequence"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)) continue;
            files.Add(new Segment(path, hour, sequence, new FileInfo(path).Length));
        }
        // The previous client used this one known filename. Count it toward the
        // same disk budget and retention, but never ingest its unsanitized text.
        // Other files are not ours to read, overwrite or delete.
        var legacy = Path.Combine(DirectoryPath, "nora.log");
        if (File.Exists(legacy) && (File.GetAttributes(legacy) & FileAttributes.ReparsePoint) == 0)
        {
            var info = new FileInfo(legacy);
            files.Add(new Segment(legacy, new DateTimeOffset(info.LastWriteTimeUtc), 0, info.Length, Legacy: true));
        }
        return files.OrderBy(file => file.Hour).ThenBy(file => file.Sequence).ThenBy(file => file.Path, StringComparer.Ordinal);
    }

    private IEnumerable<string> ReadWindowLines(Segment file, DateTimeOffset now)
    {
        try
        {
            var text = Utf8.GetString(ReadSegmentBytes(file));
            var lastNewline = text.LastIndexOf('\n');
            var cutoff = now - Retention;
            return lastNewline < 0 ? [] : text[..lastNewline].Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(line => TryRecordTime(line, out var timestamp) && timestamp >= cutoff && timestamp <= now);
        }
        catch (Exception exception) when (IsFileFailure(exception)) { return []; }
    }

    private static byte[] ReadSegmentBytes(Segment file)
    {
        using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // Never consume an append that occurred after the metadata snapshot.
        // An atomic compaction may have replaced it with a shorter valid file.
        var length = Math.Min(file.Length, stream.Length);
        if (length > MaximumBytes) throw new IOException("Journal segment exceeds the read limit.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static bool TryRecordTime(string line, out DateTimeOffset timestamp)
    {
        timestamp = default;
        return line.Length >= 26 && line[0] == '[' && line[25] == ']' &&
            DateTimeOffset.TryParseExact(line.AsSpan(1, 24), "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out timestamp);
    }

    private static string LimitExportText(string value, int maximumBytes)
    {
        if (Utf8.GetByteCount(value) <= maximumBytes) return value;
        const string separator = "\nJournal:\n";
        var marker = value.IndexOf(separator, StringComparison.Ordinal);
        var prefixEnd = marker >= 0 ? marker + separator.Length : Math.Max(0, value.IndexOf('\n') + 1);
        var prefix = FitUtf8(value[..prefixEnd], Math.Min(256 * 1024, maximumBytes / 4));
        var body = value[prefixEnd..];
        var available = maximumBytes - Utf8.GetByteCount(prefix);
        var end = body.Length;
        while (end > 0 && body[end - 1] is '\r' or '\n') end--;
        var lastStart = end == 0 ? 0 : body.LastIndexOf('\n', end - 1) + 1;
        if (Utf8.GetByteCount(body.AsSpan(lastStart, end - lastStart)) + 1 > available)
            return prefix + KeepNewestText(body[lastStart..end], available - 1) + "\n";
        return prefix + Utf8Tail(body, available, completeLines: true);
    }

    private static string KeepNewestText(string value, int maximumBytes)
    {
        if (Utf8.GetByteCount(value) <= maximumBytes) return value;
        const string marker = " [...] ";
        var head = FitUtf8(value, Math.Min(256, maximumBytes / 4));
        return head + marker + Utf8Tail(value, maximumBytes - Utf8.GetByteCount(head + marker), completeLines: false);
    }

    private static string Utf8Tail(string value, int maximumBytes, bool completeLines)
    {
        if (maximumBytes <= 0) return "";
        var start = value.Length;
        var remaining = maximumBytes;
        while (start > 0)
        {
            var pair = start > 1 && char.IsLowSurrogate(value[start - 1]) && char.IsHighSurrogate(value[start - 2]);
            var bytes = pair ? 4 : value[start - 1] <= 0x7f ? 1 : value[start - 1] <= 0x7ff ? 2 : 3;
            if (bytes > remaining) break;
            start -= pair ? 2 : 1;
            remaining -= bytes;
        }
        if (completeLines && start > 0 && value[start - 1] != '\n')
        {
            var newline = value.IndexOf('\n', start);
            if (newline >= 0) start = newline + 1;
        }
        return value[start..];
    }

    private DateTimeOffset Now() => _utcNow().ToUniversalTime();
    private static DateTimeOffset Expiry(DateTimeOffset timestamp)
        => timestamp <= DateTimeOffset.MaxValue - Retention ? timestamp + Retention : DateTimeOffset.MaxValue;
    private static DateTimeOffset Hour(DateTimeOffset now) => new(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
    private static string FitUtf8(string value, int maximumBytes)
    {
        if (Utf8.GetByteCount(value) <= maximumBytes) return value;
        const string suffix = " [truncated]";
        var remaining = maximumBytes - Utf8.GetByteCount(suffix);
        var result = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > remaining) break;
            result.Append(rune.ToString());
            remaining -= rune.Utf8SequenceLength;
        }
        return result.Append(suffix).ToString();
    }
    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception exception) when (IsFileFailure(exception)) { return false; }
    }
    private static bool IsFileFailure(Exception exception)
        => exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
    private sealed record Segment(string Path, DateTimeOffset Hour, long Sequence, long Length, bool Legacy = false);
}
#endif
