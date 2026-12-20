#if WINDOWS
using System.IO;

namespace Nvp;

internal static class NoraTrafficHistorySelfTests
{
    internal static int Run(TextWriter output)
    {
        var fixtureBase = Path.GetFullPath(NoraSelfTestPaths.BaseDirectory);
        var root = Path.GetFullPath(Path.Combine(fixtureBase, "nora-traffic-history-" + Guid.NewGuid().ToString("N")));
        var created = false;
        NoraSubscriptionInfo? protectedFixture = null;
        try
        {
            Require(!Directory.Exists(root) && root.StartsWith(fixtureBase.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "fresh bounded fixture directory");
            Directory.CreateDirectory(root);
            created = true;
            var now = new DateTimeOffset(2031, 4, 10, 12, 0, 0, TimeSpan.Zero);
            NoraTrafficHistory Open(string name) => NoraTrafficHistory.Open(Path.Combine(root, name), () => now);

            var completed = Open("completed");
            completed.Checkpoint(TimeSpan.FromSeconds(20), 30, 40);
            completed.Complete(TimeSpan.FromSeconds(20), 30, 40);
            Require(completed.Records.Count == 0, "an unsuccessful attempt without Begin has no history record");
            completed.Begin("Germany", false);
            completed.Begin("duplicate state notification", false);
            now = now.AddSeconds(12);
            completed.Complete(TimeSpan.FromSeconds(12), 100, 200);
            completed.Complete(TimeSpan.Zero, 0, 0);
            var one = completed.Records.Single();
            Require(one.ProfileName == "Germany" && one.DurationSeconds == 12 && one.UplinkBytes == 100 && one.DownlinkBytes == 200 && one.EndedAt == now,
                "successful session completes once with final values despite duplicate Begin/Stop");
            Require(Open("completed").Records.Count == 1, "normal restart does not duplicate a completed session");
            output.WriteLine("PASS: success-only history and idempotent completion");

            var interrupted = Open("interrupted");
            interrupted.Begin("France", false);
            now = now.AddSeconds(3);
            interrupted.Checkpoint(TimeSpan.FromSeconds(3), 30, 60);
            var checkpointAt = now;
            now = now.AddSeconds(5);
            interrupted.Checkpoint(TimeSpan.FromSeconds(8), 80, 160);
            now = now.AddHours(1);
            var recovered = Open("interrupted");
            var recoveredRecord = recovered.Records.Single();
            Require(recoveredRecord.EndedAt == checkpointAt && recoveredRecord.DurationSeconds == 3 && recoveredRecord.UplinkBytes == 30 && recoveredRecord.DownlinkBytes == 60,
                "interrupted success recovers its last persisted checkpoint without offline time");
            recovered.Complete(TimeSpan.FromHours(1), 900, 900);
            Require(recovered.Records.Count == 1 && Open("interrupted").Records.Count == 1, "recovery clears pending state atomically and repeated reopen/Stop is inert");
            output.WriteLine("PASS: checkpoint throttling and exactly-once restart recovery");

            var history = Open("limit");
            for (var index = 1; index <= 12; index++)
            {
                history.Begin("Profile " + index, false);
                now = now.AddSeconds(1);
                history.Complete(TimeSpan.FromSeconds(index), index, index * 2);
            }
            var lastTen = Open("limit").Records;
            Require(lastTen.Count == 10 && lastTen[0].ProfileName == "Profile 12" && lastTen[^1].ProfileName == "Profile 3", "only last ten completed sessions survive, newest first");
            history.Begin("Clamp", false);
            history.Checkpoint(TimeSpan.FromSeconds(7), 70, 90);
            history.Complete(TimeSpan.FromSeconds(-3), -1, -2);
            Require(history.Records[0].DurationSeconds == 7 && history.Records[0].UplinkBytes == 70 && history.Records[0].DownlinkBytes == 90, "final counter resets cannot erase a previous successful checkpoint");
            output.WriteLine("PASS: ten-session ordering and monotonic final counters");

            var privacy = Open("privacy");
            foreach (var label in new[] { "198.51.100.8:443", "node.example.test", "https://provider.example.test/token", "token=synthetic-secret", "2001:db8::8", @"G:\Users\Synthetic\profile.json" })
            {
                privacy.Begin(label, true);
                privacy.Complete(TimeSpan.FromSeconds(1), 1, 2);
            }
            Require(privacy.Records.All(record => record.ProfileName == NoraProtectedDisplay.FallbackLabel), "connection addresses, URLs, credentials and paths never become history labels");
            privacy.Begin("VLESS", true);
            privacy.Complete(TimeSpan.FromSeconds(2), 3, 4);
            Require(privacy.Records[0].ProfileName == "VLESS", "a safe protected protocol label remains useful");
            var privacyFile = Path.Combine(root, "privacy", "traffic-history.json");
            var savedText = File.ReadAllText(privacyFile);
            Require(!savedText.Contains("198.51.100.8", StringComparison.Ordinal) && !savedText.Contains("synthetic-secret", StringComparison.Ordinal) && !savedText.Contains("example.test", StringComparison.Ordinal), "privacy applies before persistence");
            privacy.Begin("LateSecretLabel", false);
            privacy.Complete(TimeSpan.FromSeconds(3), 5, 6);
            protectedFixture = new NoraSubscriptionInfo
            {
                Id = "traffic-protection-" + Guid.NewGuid().ToString("N"), AppMetadata = new NoraSubscriptionMetadataState { Protected = true },
                Servers = [new NoraSubscriptionServer { Host = "LateSecretLabel", Port = 443 }]
            };
            NoraProtectedDisplay.Register(protectedFixture);
            Require(privacy.Records.All(record => record.ProfileName != "LateSecretLabel") && !File.ReadAllText(privacyFile).Contains("LateSecretLabel", StringComparison.Ordinal), "display protection is re-applied and persisted when policy changes");
            output.WriteLine("PASS: protected names and read-time privacy");

            var corruptDirectory = Path.Combine(root, "corrupt");
            Directory.CreateDirectory(corruptDirectory);
            File.WriteAllText(Path.Combine(corruptDirectory, "traffic-history.json"), "{unfinished");
            var corrupt = Open("corrupt");
            Require(corrupt.Records.Count == 0, "corrupt history opens as an empty usable view");
            corrupt.Begin("Recovered", false);
            corrupt.Complete(TimeSpan.FromSeconds(1), 1, 1);
            Require(Open("corrupt").Records.Count == 1, "new atomic writes recover from corrupt storage");
            var unavailablePath = Path.Combine(root, "not-a-directory");
            File.WriteAllText(unavailablePath, "fixture");
            var unavailable = NoraTrafficHistory.Open(unavailablePath, () => now);
            unavailable.Begin("Memory history", false);
            unavailable.Complete(TimeSpan.FromSeconds(2), 4, 8);
            Require(unavailable.Records.Count == 1, "storage failure preserves in-memory UI and does not throw into connection lifecycle");
            output.WriteLine("PASS: missing/corrupt/unavailable storage tolerance");

            var atomic = Open("atomic");
            atomic.Begin("Atomic", false);
            atomic.Checkpoint(TimeSpan.FromSeconds(5), 10, 20);
            var atomicPath = Path.Combine(root, "atomic", "traffic-history.json");
            var previous = File.ReadAllText(atomicPath);
            using (var locked = new FileStream(atomicPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                atomic.Complete(TimeSpan.FromSeconds(8), 40, 50);
                atomic.Complete(TimeSpan.FromSeconds(8), 40, 50);
                Require(atomic.Records.Count == 1 && File.ReadAllText(atomicPath) == previous, "failed atomic replacement leaves previous checkpoint and one in-memory completion");
            }
            atomic.Complete(TimeSpan.Zero, 0, 0);
            Require(Open("atomic").Records is [{ DurationSeconds: 8, UplinkBytes: 40, DownlinkBytes: 50 }], "retry commits one final record and clears its pending checkpoint");
            Require(!Directory.GetFiles(Path.Combine(root, "atomic"), "*.tmp").Any(), "temporary checkpoint files are cleaned");
            output.WriteLine("TRAFFIC HISTORY SELF-TEST PASS");
            return 0;
        }
        catch (Exception exception)
        {
            output.WriteLine("TRAFFIC HISTORY SELF-TEST FAIL: " + exception.GetType().Name + ": " + NoraLogStore.Sanitize(exception.Message));
            return 1;
        }
        finally
        {
            if (protectedFixture is not null)
            {
                protectedFixture.AppMetadata = new NoraSubscriptionMetadataState();
                NoraProtectedDisplay.Register(protectedFixture);
            }
            if (created && root.StartsWith(fixtureBase.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root).StartsWith("nora-traffic-history-", StringComparison.Ordinal))
                try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
#endif
