#if WINDOWS
using System.IO;
using System.Reflection;
using System.Text;

namespace Nvp;

// Filesystem-only tests: explicit fresh synthetic directories, an injected UTC
// clock, no application construction, default data root, network, audio or core.
internal static class NoraLogStoreSelfTests
{
    internal static int Run(TextWriter output)
    {
        var fixtureBase = Path.GetFullPath(NoraSelfTestPaths.BaseDirectory);
        var root = Path.GetFullPath(Path.Combine(fixtureBase, "nora-log-store-" + Guid.NewGuid().ToString("N")));
        var created = false;
        NoraSubscriptionInfo? protectedFixture = null;
        try
        {
            Require(!Directory.Exists(root) && root.StartsWith(fixtureBase.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "fresh bounded fixture directory");
            Directory.CreateDirectory(root);
            created = true;
            var now = new DateTimeOffset(2031, 4, 10, 12, 30, 0, TimeSpan.Zero);
            NoraLogStore Open(string name, long budget = NoraLogStore.MaximumBytes, int segment = 1024 * 1024)
                => NoraLogStore.TryOpen(Path.Combine(root, name), () => now, budget, segment)
                   ?? throw new InvalidOperationException("synthetic journal open failed");

            var first = Open("restart");
            Require(first.Append("earlier-launch") && first.Append("same-launch"), "first launch persists records");
            var restarted = Open("restart");
            Require(restarted.Append("later-launch"), "second launch appends");
            var recent = restarted.ReadRecent(3);
            Require(recent.Count == 3 && recent[0].EndsWith("earlier-launch", StringComparison.Ordinal) && recent[2].EndsWith("later-launch", StringComparison.Ordinal), "restart preserves chronological history instead of truncating it");
            Require(restarted.ReadRecent(1).Single().EndsWith("later-launch", StringComparison.Ordinal), "recent view selects the latest record");
            output.WriteLine("PASS: persistent launch history and recent ordering");

            var bounded = Open("bounds", 4096, 1024);
            for (var index = 0; index < 40; index++) Require(bounded.Append("entry-" + index.ToString("D3") + " " + new string('x', 210)), "bounded append succeeds");
            Require(bounded.Append("newest-record"), "last bounded entry");
            var files = Directory.GetFiles(bounded.DirectoryPath, "nora-journal-*.log");
            Require(files.Length > 1 && files.Sum(path => new FileInfo(path).Length) <= 4096, "rotation obeys aggregate byte limit");
            var boundedText = bounded.ReadAllSafeExport();
            Require(!boundedText.Contains("entry-000", StringComparison.Ordinal) && boundedText.Contains("newest-record", StringComparison.Ordinal) && Encoding.UTF8.GetByteCount(boundedText) <= 4096, "oldest data evicts first and export is bounded too");
            Require(bounded.Append(string.Concat(Enumerable.Repeat("Unicode 🌐 Привет ", 6000))), "oversized Unicode entry truncates safely");
            foreach (var path in Directory.GetFiles(bounded.DirectoryPath, "nora-journal-*.log"))
                _ = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
            Require(Directory.GetFiles(bounded.DirectoryPath, "nora-journal-*.log").Sum(path => new FileInfo(path).Length) <= 4096, "oversized entry never exceeds disk cap or breaks UTF8");
            output.WriteLine("PASS: rotation, aggregate/export limits and Unicode truncation");

            var age = Open("age");
            Require(age.Append("retained-history"), "age fixture persists");
            now = now.AddDays(6);
            Require(age.ReadRecent().Count == 1, "history survives within retention window");
            now = now.AddDays(2);
            Require(age.ReadRecent().Count == 0 && !Directory.GetFiles(age.DirectoryPath, "nora-journal-*.log").Any(), "expired history is removed by entry-hour age, not refreshed file metadata");
            now = now.AddDays(-8);
            output.WriteLine("PASS: seven-day retention with an injected clock");

            VerifyRollingWindow(root, output);
            VerifyCapacity(root, output);

            var safety = Open("safety");
            var secrets = new[] { "multi word secret", "credential-fixture", "identity-fixture", "private-fixture", "bearer-fixture", "source-fixture" };
            var unsafeLine = "password=\"multi word secret\" credential_id=credential-fixture credential_name=identity-fixture " +
                "{\"private_key\":\"private-fixture\"} Bearer bearer-fixture https://subscription.example.test/source-fixture " +
                "trojan://synthetic-password@203.0.113.8:443 vless://11111111-1111-4111-8111-111111111111@198.51.100.8:443 " +
                "11111111-1111-4111-8111-111111111111 G:\\Users\\Synthetic Person\\profile.json";
            Require(safety.Append(unsafeLine), "redacted journal entry persists");
            Require(safety.Append("password=\"unfinished secret phrase"), "unterminated quoted credential persists safely");
            var persisted = string.Join("", Directory.GetFiles(safety.DirectoryPath, "nora-journal-*.log").Select(File.ReadAllText));
            Require(secrets.All(secret => !persisted.Contains(secret, StringComparison.Ordinal)) && !persisted.Contains("11111111-1111", StringComparison.Ordinal) && !persisted.Contains("Synthetic Person", StringComparison.Ordinal) && !persisted.Contains("unfinished secret phrase", StringComparison.Ordinal), "secrets, links, IDs and profile names are sanitized before disk write");
            Require(safety.Append("endpoint late-protection.example.test"), "late protection fixture is initially ordinary");
            protectedFixture = new NoraSubscriptionInfo
            {
                Id = "journal-protection-" + Guid.NewGuid().ToString("N"), AppMetadata = new NoraSubscriptionMetadataState { Protected = true },
                SourceUrl = "https://subscription.example.test/private-journal-fixture",
                Servers = [new NoraSubscriptionServer { Host = "late-protection.example.test", Port = 443 }]
            };
            NoraProtectedDisplay.Register(protectedFixture);
            var export = safety.ReadAllSafeExport(unsafeLine);
            Require(!export.Contains("late-protection.example.test", StringComparison.Ordinal) && secrets.All(secret => !export.Contains(secret, StringComparison.Ordinal)), "export re-applies current protection and sanitizes additional reports");
            Require(!safety.ReadRecent().Any(line => line.Contains("late-protection.example.test", StringComparison.Ordinal)), "hydrated view also applies current protection");
            var exportPath = Path.Combine(root, "safe-export.txt");
            Require(safety.TryExportTo(exportPath, unsafeLine) && File.ReadAllText(exportPath).Contains("NORA VPN", StringComparison.Ordinal), "safe export writes a readable text artifact");
            var zipPath = Path.Combine(root, "safe-export.zip");
            Require(safety.TryExportTo(zipPath, unsafeLine), "safe ZIP export succeeds");
            using (var zip = System.IO.Compression.ZipFile.OpenRead(zipPath))
            {
                Require(zip.Entries.Count == 1 && zip.Entries[0].FullName == "nora-journal.txt", "ZIP contains only the sanitized journal");
                using var reader = new StreamReader(zip.Entries[0].Open(), Encoding.UTF8);
                var journal = reader.ReadToEnd();
                Require(journal.Contains("NORA VPN", StringComparison.Ordinal) && secrets.All(secret => !journal.Contains(secret, StringComparison.Ordinal)) &&
                    !journal.Contains("late-protection.example.test", StringComparison.Ordinal), "ZIP reuses the bounded redacted export");
            }
            Require(!safety.TryExportTo(Path.Combine(safety.DirectoryPath, "nora.log")), "export cannot overwrite journal state");
            output.WriteLine("PASS: sanitization before persistence and again at view/export time");

            var crash = Open("partial");
            Require(crash.Append("complete-before-interruption"), "partial fixture starts with a complete record");
            var partialPath = Directory.GetFiles(crash.DirectoryPath, "nora-journal-*.log").Single();
            File.AppendAllText(partialPath, "unterminated-fragment", new UTF8Encoding(false));
            var recovered = Open("partial");
            Require(recovered.Append("complete-after-restart") && recovered.ReadRecent().Count == 2 && !recovered.ReadAllSafeExport().Contains("unterminated-fragment", StringComparison.Ordinal), "partial trailing writes are ignored without losing complete history");
            output.WriteLine("PASS: interrupted-tail recovery");

            var parallel = Open("parallel");
            var failures = 0;
            Parallel.For(0, 100, index => { if (!parallel.Append("parallel-entry-" + index.ToString("D3"))) Interlocked.Increment(ref failures); });
            Require(failures == 0 && parallel.ReadRecent(200).Count == 100, "concurrent calls retain one complete record per append");
            var lockedPath = Directory.GetFiles(parallel.DirectoryPath, "nora-journal-*.log").Single();
            using (var locked = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Require(!parallel.Append("cannot-write-locked-file"), "locked-file append fails without throwing into caller");
            Require(parallel.Append("resumed-after-lock"), "journal resumes after a transient file failure");
            var notDirectory = Path.Combine(root, "not-a-directory");
            File.WriteAllText(notDirectory, "fixture");
            Require(NoraLogStore.TryOpen(notDirectory) is null && NoraLogStore.TryOpen("relative-journal") is null, "invalid storage does not prevent application startup or resolve a default app path");
            output.WriteLine("PASS: concurrent appends and transient I/O failure isolation");

            var legacyDirectory = Path.Combine(root, "legacy");
            Directory.CreateDirectory(legacyDirectory);
            var legacyPath = Path.Combine(legacyDirectory, "nora.log");
            File.WriteAllText(legacyPath, "legacy-private-fixture " + new string('x', 2000));
            File.SetLastWriteTimeUtc(legacyPath, now.UtcDateTime);
            var legacy = Open("legacy", 4096, 1024);
            for (var index = 0; index < 20; index++) Require(legacy.Append("current-journal " + new string('x', 200)), "legacy budget append");
            Require(Directory.GetFiles(legacyDirectory, "*.log").Sum(path => new FileInfo(path).Length) <= 4096 && !legacy.ReadAllSafeExport().Contains("legacy-private-fixture", StringComparison.Ordinal), "known legacy file counts toward cap without being imported or exported");
            File.WriteAllText(legacyPath, "legacy-private-fixture");
            var foreignPath = Path.Combine(legacyDirectory, "unrelated.txt");
            File.WriteAllText(foreignPath, "untouched");
            Require(legacy.Clear() && !File.Exists(legacyPath) && !Directory.GetFiles(legacyDirectory, "nora-journal-*.log").Any() && File.ReadAllText(foreignPath) == "untouched", "explicit clear removes only journal and known regular legacy file");
            Require(legacy.Append("after-explicit-clear") && legacy.ReadRecent().Count == 1, "clear leaves a usable persistent journal");
            output.WriteLine("PASS: conservative legacy accounting and explicit owned-file clearing");

            var assembly = typeof(NoraApplicationIdentity).Assembly;
            var declared = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Trim();
            Require(!string.IsNullOrWhiteSpace(NoraApplicationIdentity.CurrentVersion) && (string.IsNullOrWhiteSpace(declared) || NoraApplicationIdentity.FullVersion == declared), "running identity comes from the actual assembly");
            output.WriteLine("LOG STORE SELF-TEST PASS");
            return 0;
        }
        catch (Exception exception)
        {
            output.WriteLine("LOG STORE SELF-TEST FAIL: " + exception.GetType().Name + ": " + NoraLogStore.Sanitize(exception.Message));
            return 1;
        }
        finally
        {
            if (protectedFixture is not null)
            {
                protectedFixture.AppMetadata = new NoraSubscriptionMetadataState();
                NoraProtectedDisplay.Register(protectedFixture);
            }
            // Only our freshly-created, uniquely named child can be removed.
            if (created && root.StartsWith(fixtureBase.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root).StartsWith("nora-log-store-", StringComparison.Ordinal))
                try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string ReadZip(string path, long limit)
    {
        Require(new FileInfo(path).Length <= limit, "final ZIP including headers fits the byte limit");
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        var entry = archive.Entries.Single();
        Require(entry.FullName == "nora-journal.txt", "ZIP contains only the journal");
        using var reader = new StreamReader(entry.Open(), new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    private static void VerifyRollingWindow(string root, TextWriter output)
    {
        var directory = Path.Combine(root, "rolling");
        var start = new DateTimeOffset(2031, 4, 1, 12, 30, 0, TimeSpan.Zero).AddMilliseconds(123);
        var now = start;
        NoraLogStore Reopen() => NoraLogStore.TryOpen(directory, () => now) ?? throw new IOException("journal unavailable");
        var journal = Reopen();
        var events = new List<(DateTimeOffset At, string Name)>();
        void Write(DateTimeOffset at, string name)
        {
            now = at;
            Require(journal.Append(name), "append in rolling window");
            events.Add((at, name));
        }
        void Check(string state)
        {
            var cutoff = now.AddHours(-168);
            var expected = events.Where(item => item.At >= cutoff && item.At <= now).Select(item => item.Name).ToArray();
            var zip = Path.Combine(root, "rolling.zip");
            Require(journal.TryExportTo(zip), "rolling ZIP export");
            var actual = ReadZip(zip, 25_000_000);
            var disk = Directory.GetFiles(directory, "nora-journal-*.log").SelectMany(File.ReadLines).ToArray();
            static string[] Names(IEnumerable<string> lines) => lines.Where(line => line.Contains("window-event-"))
                .Select(line => line[(line.IndexOf("window-event-", StringComparison.Ordinal))..].Trim()).ToArray();
            Require(Names(actual.Split('\n')).SequenceEqual(expected), state + " ZIP has the exact chronological window");
            Require(Names(journal.ReadRecent(1000)).SequenceEqual(expected), state + " recent history matches export");
            Require(Names(disk).Order().SequenceEqual(expected.Order()), state + " only expired disk records were pruned");
        }
        for (var day = 0; day <= 15; day++)
        {
            var time = start.AddDays(day);
            Write(time.AddMilliseconds(-1), $"window-event-{day:D2}-before");
            Write(time, $"window-event-{day:D2}-exact");
            if (day is 7 or 15)
            {
                Check($"day {day + 1}");
                journal = Reopen();
                Check($"reopened day {day + 1}");
                now = time.AddMilliseconds(1);
                Check($"next millisecond day {day + 1}");
            }
            Write(time.AddMinutes(29), $"window-event-{day:D2}-later");
        }
        for (var i = 0; i < 265; i++)
        {
            journal = Reopen();
            Write(now.AddMilliseconds(1), $"window-event-restart-{i:D3}");
        }
        Check("frequent restarts with spare capacity");
        output.WriteLine("PASS: days 8 and 16, exact inclusive 168-hour cutoff, millisecond rollover and frequent restarts");
    }

    private static void VerifyCapacity(string root, TextWriter output)
    {
        const long limit = 25_000_000;
        Require(NoraLogStore.MaximumBytes == limit, "decimal journal limit");
        var directory = Path.Combine(root, "full-size");
        var now = new DateTimeOffset(2031, 4, 16, 12, 30, 0, TimeSpan.Zero);
        NoraLogStore Reopen() => NoraLogStore.TryOpen(directory, () => now) ?? throw new IOException("journal unavailable");
        var journal = Reopen();
        var payload = new string('x', 15_950);
        // Use the real store and production budget across multiple rotations.
        for (var i = 0; i < 1610; i++)
        {
            now = now.AddMilliseconds(1);
            Require(journal.Append($"capacity-{i:D4} " + payload), "production-size journal continues to accept records");
        }
        long OnDisk() => Directory.GetFiles(directory, "*.log").Sum(path => new FileInfo(path).Length);
        Require(OnDisk() is > 23_000_000 and <= limit, "decimal disk limit after overflow");
        journal = Reopen();
        Require(journal.Append("newest-after-restart") && OnDisk() <= limit, "new tail fits after full journal restart");
        var zip = Path.Combine(root, "full-size.zip");
        Require(journal.TryExportTo(zip), "full-size ZIP export");
        var text = ReadZip(zip, limit);
        Require(!text.Contains("capacity-0000 ") && text.Contains("capacity-1609 ") &&
                text.TrimEnd().EndsWith("newest-after-restart", StringComparison.Ordinal), "ZIP retains newest records after overflow");
        output.WriteLine($"PASS: production overflow/restart, disk={OnDisk()}, ZIP={new FileInfo(zip).Length}, fresh tail present");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
#endif
