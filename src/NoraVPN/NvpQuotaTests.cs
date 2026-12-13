using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nvp;

internal static class NvpQuotaTests
{
    internal static int Run(TextWriter output)
    {
        var root = Path.Combine(Path.GetTempPath(), "krot-billing-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "profile.json");
        const string owner = "fixture";
        string Key() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string Id(int i) => owner + "-" + i.ToString("x32");
        static void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
        }
        try
        {
            Directory.CreateDirectory(root);
            var config = new NvpConfig
            {
                Schema = "nvp-server-v1", CredentialId = "legacy", CredentialKey = Key(),
                PanelOwner = owner, Tunnel = new NvpTunnelConfig { Cidr = "10.66.0.0/16" },
                Credentials = [new NvpCredential { Id = Id(0), Key = Key(), Name = "old", ClientIp = "10.66.0.10", UplinkBytes = 5, DownlinkBytes = 8 }]
            };
            File.WriteAllText(path, JsonSerializer.Serialize(config, NvpConfig.JsonOptions()));
            var pool = NvpAddressPool.For(config.Tunnel);
            Check(pool.IsHost("10.66.1.0", true) && pool.IsHost("10.66.0.255", true) &&
                !pool.IsHost("10.66.255.255", true) && !pool.IsHost("10.67.0.1", true) &&
                !pool.IsHost("10.66.0.1", true), "pool bounds");
            var reserved = Enumerable.Range(10,246).Select(n => $"10.66.0.{n}").ToHashSet();
            Check(pool.Allocate(reserved, ip => ip == "10.66.1.0") == "10.66.1.1", "relay crossing /24");
            Check(WindowsNet.CidrToMask(pool.PrefixLength) == "255.255.0.0" &&
                WindowsNet.CidrToMask(NvpAddressPool.For(new NvpTunnelConfig()).PrefixLength) == "255.255.255.0", "Windows masks");

            JsonElement Sync(object data, bool valid = true)
            {
                var before = File.ReadAllBytes(path);
                using var result = new StringWriter();
                int status = NvpProfileStore.SyncUsers(path,new StringReader(JsonSerializer.Serialize(data)), result);
                using var document = JsonDocument.Parse(result.ToString());
                Check(status == (valid ? 0 : 1) && document.RootElement.GetProperty("ok").GetBoolean() == valid, "snapshot status");
                Check(!result.ToString().Contains("credential_key") && !result.ToString().Contains(config.CredentialKey), "secret disclosure");
                if (!valid) Check(before.SequenceEqual(File.ReadAllBytes(path)), "rejected snapshot changed profile");
                return document.RootElement.Clone();
            }
            JsonElement Stats()
            {
                var before = File.ReadAllBytes(path);
                var result = Sync(new { owner, action = "stats" });
                Check(before.SequenceEqual(File.ReadAllBytes(path)) && result.GetProperty("schema_version").GetInt32() == 2, "read-only stats");
                return result;
            }
            object Device(int index, long? quota, long epoch = 0, long other = 0, bool enabled = true, string? ip = null, string user = "42")
                => new
                {
                    id = Id(index), key = Key(), name = "test", enabled, user_id = user,
                    client_ip = ip ?? $"10.66.{(index + 10) >> 8}.{(index + 10) & 255}",
                    quota_bytes = quota, quota_epoch = epoch, used_bytes = other
                };
            JsonElement Apply(long revision, object[] credentials, bool valid = true)
                => Sync(new { owner, revision, credentials, allow_empty = credentials.Length == 0,
                    pool_cidr = config.Tunnel.Cidr, server_ip = config.Tunnel.ServerIp }, valid);
            var many = Enumerable.Range(0, 2048).Select(i => Device(i, 100000, other: 500)).ToArray();
            var large = Apply(1, many);
            Check(large.GetProperty("count").GetInt32() == many.Length &&
                large.GetProperty("users")[0].GetProperty("used_bytes").GetInt64() == 513, "large snapshot and v1 migration");
            Apply(1, many, false);
            Apply(2,[Device(1,100),Device(2,200)],false);
            Apply(2,[Device(0,100),Device(1,100,ip:"10.66.0.10")],false);
            Apply(2,[Device(0,100,ip:"10.66.255.255")],false);
            Apply(2,[Device(0,-1)],false);
            Sync(new { owner, revision = 2, credentials = new[] { Device(1, 100) }, pool_cidr = "10.66.0.0/24" }, false);

            Apply(2,[Device(0, 1024, other: 11),Device(1, 1024,other: 11)]);
            var ledger = new NvpQuotaLedger(path,owner);
            NvpCredential[] Reload()
            {
                var current = NvpConfig.Load(path);
                ledger.Update(current);
                return current.Credentials.ToArray();
            }
            var devices = Reload();
            Check(devices.All(c => ledger.Admit(c)), "initial auth");
            var allowed = 0;
            Parallel.For(0, 160, i =>
            {
                if (ledger.Admit(devices[i % 2], up: i % 2 == 0 ? 10 : 0, down: i % 2 != 0 ? 10 : 0))
                    Interlocked.Increment(ref allowed);
            });
            Check(allowed == 100 && !ledger.Admit(devices[0]) && !ledger.Available(devices[1]), "atomic shared quota");
            ledger.Flush();
            var full = Stats().GetProperty("users")[0];
            Check(full.GetProperty("used_bytes").GetInt64() == 1024 && full.GetProperty("exhausted").GetBoolean(), "exact billing");
            Check(Apply(3,[]).GetProperty("users")[0].GetProperty("used_bytes").GetInt64() == 1024, "revocation keeps history");
            Apply(4,[Device(3,1024,other:11)]);
            ledger = new NvpQuotaLedger(path,owner);
            var rotated = Reload().Single();
            Check(!ledger.Admit(rotated), "restart and rotation preserve quota");
            Apply(5,[Device(3,1030,other:11)]);
            rotated = Reload().Single();
            Check(ledger.Admit(rotated) && !ledger.Admit(rotated,up:7) && !ledger.Available(rotated), "crossing last packet denied");
            Apply(6,[Device(3,1024,epoch:1), Device(4,null,user:"99")]);
            var reset = Reload();
            Check(ledger.Admit(reset[0],down:128) && ledger.Admit(reset[1],up:65535), "period reset and unlimited");
            ledger.Flush();
            var user = Stats().GetProperty("users").EnumerateArray().Single(row => row.GetProperty("user_id").GetString() == "42");
            Check(user.GetProperty("used_bytes").GetInt64() == 128 && !user.GetProperty("exhausted").GetBoolean(), "reset counters");
            Apply(7,[Device(3,1024,epoch:0)],false);
            Apply(7,[Device(3,1024,epoch:1,enabled:false)]);
            Check(!ledger.Admit(Reload().Single()), "disabled");
            Apply(8,[Device(3,0,epoch:2)]);
            Check(!ledger.Admit(Reload().Single()), "zero quota");
            Apply(9,[Device(3,100,epoch:3)]);
            Check(ledger.Admit(Reload().Single(),up:50), "reservation");
            ledger = new NvpQuotaLedger(path,owner);
            Check(!ledger.Admit(Reload().Single()), "crash cannot restore reserved bytes");
            output.WriteLine("KROT MANAGEMENT PASS: 2048 devices, /16 allocation, Windows masks, migration, atomic shared quota, rotation, removal, reset, disabled, unlimited, crash recovery");
            return 0;
        }
        catch (Exception ex) { output.WriteLine("KROT MANAGEMENT FAIL: " + ex.Message); return 1; }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
