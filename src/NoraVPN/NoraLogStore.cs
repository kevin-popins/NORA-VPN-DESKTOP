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
    internal const long MaximumBytes = 25L * 1024 * 1024;
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private const int DefaultSegmentBytes = 1024 * 1024;
    private const int MaximumFiles = 256;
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
            return store.Prune(store.Now(), 0, 0) ? store : null;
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
                var current = _currentPath is null ? null : new FileInfo(_currentPath);
                var newSegment = current is null || !current.Exists || _currentHour != hour || current.Length + payload.Length > _segmentBytes;
                if (!Prune(now, payload.Length, newSegment ? 1 : 0)) return false;
                if (newSegment)
                {
                    var sequence = Segments().Select(file => file.Sequence).DefaultIfEmpty(0).Max() + 1;
                    var name = "nora-journal-" + hour.ToString("yyyyMMdd'T'HH", CultureInfo.InvariantCulture) + "-" +
                        sequence.ToString("D20", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".log";
                    _currentPath = Path.Combine(DirectoryPath, name);
                    _currentHour = hour;
                }
                using var stream = new FileStream(_currentPath!, newSegment ? FileMode.CreateNew : FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(payload);
                stream.Flush();
                return true;
            }
            catch (Exception exception) when (IsFileFailure(exception)) { _currentPath = null; return false; }
        }
    }

    internal IReadOnlyList<string> ReadRecent(int maximumLines = 400)
    {
        maximumLines = Math.Clamp(maximumLines, 0, 10_000);
        if (maximumLines == 0) return [];
        lock (_gate)
        {
            try
            {
                var now = Now();
                Prune(now, 0, 0);
                var recent = new LinkedList<string>();
                foreach (var file in ReadableSegments(now).Reverse())
                {
                    var tail = ReadCompleteLines(file).TakeLast(maximumLines - recent.Count).ToArray();
                    for (var index = tail.Length - 1; index >= 0; index--) recent.AddFirst(Sanitize(tail[index]));
                    if (recent.Count >= maximumLines) break;
                }
                return recent.ToArray();
            }
            catch (Exception exception) when (IsFileFailure(exception)) { return []; }
        }
    }

    internal string ReadAllSafeExport(string? additionalReport = null)
    {
        lock (_gate)
        {
            var now = Now();
            var header = $"NORA VPN {FitUtf8(Sanitize(NoraApplicationIdentity.FullVersion), 256)}\nExported UTC: {now:O}\nJournal retention: up to 7 days / 25 MiB.\n";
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
                Prune(now, 0, 0);
                foreach (var file in ReadableSegments(now))
                foreach (var raw in ReadCompleteLines(file))
                {
                    // Reapply current protection: a provider may protect an
                    // endpoint after an earlier unprotected entry was stored.
                    var text = Sanitize(raw) + "\n";
                    var count = Utf8.GetByteCount(text);
                    if (count > available) continue;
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
            WriteExportPayload(temporary, ReadAllSafeExport(additionalReport), Path.GetExtension(target).Equals(".zip", StringComparison.OrdinalIgnoreCase));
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
                _currentPath = null;
                var cleared = true;
                foreach (var file in Segments()) cleared &= TryDelete(file.Path);
                return cleared;
            }
            catch (Exception exception) when (IsFileFailure(exception)) { return false; }
        }
    }

    internal static void WriteExportPayload(string path, string sanitizedText, bool zip)
    {
        if (!zip)
        {
            File.WriteAllText(path, sanitizedText, Utf8);
            return;
        }
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create);
        var entry = archive.CreateEntry("nora-journal.txt", System.IO.Compression.CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Utf8);
        writer.Write(sanitizedText);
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

    private bool Prune(DateTimeOffset now, int incomingBytes, int incomingFiles)
    {
        var files = Segments().ToList();
        foreach (var file in files.ToArray())
            if (file.Hour < now - Retention || !file.Legacy && (file.Hour > Hour(now) || file.Length > _segmentBytes))
                if (TryDelete(file.Path)) files.Remove(file);
        var total = files.Sum(file => file.Length);
        foreach (var file in files.ToArray())
        {
            if (total + incomingBytes <= _maximumBytes && files.Count + incomingFiles <= MaximumFiles) break;
            if (!TryDelete(file.Path)) continue;
            files.Remove(file);
            total -= file.Length;
        }
        return total + incomingBytes <= _maximumBytes && files.Count + incomingFiles <= MaximumFiles &&
               files.All(file => file.Hour >= now - Retention && (file.Legacy || file.Hour <= Hour(now) && file.Length <= _segmentBytes));
    }

    private IEnumerable<Segment> ReadableSegments(DateTimeOffset now)
        => Segments().Where(file => !file.Legacy && file.Hour >= now - Retention && file.Hour <= Hour(now) && file.Length <= _segmentBytes);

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

    private IEnumerable<string> ReadCompleteLines(Segment file)
    {
        try
        {
            using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[(int)Math.Min(stream.Length, _segmentBytes)];
            stream.ReadExactly(bytes);
            var text = Utf8.GetString(bytes);
            var lastNewline = text.LastIndexOf('\n');
            return lastNewline < 0 ? [] : text[..lastNewline].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception exception) when (IsFileFailure(exception)) { return []; }
    }

    private DateTimeOffset Now() => _utcNow().ToUniversalTime();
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
