using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nvp;

internal static partial class NvpProfileStore
{
    private sealed record PanelSnapshot(string Owner, long Revision, bool AllowEmpty, PanelUser[]? Credentials,
        string? Action = null, string? PoolCidr = null, string? ServerIp = null);
    private sealed record PanelUser(string Id, string Key, string Name, bool Enabled, string ClientIp,
        DateTimeOffset? ExpiresAt, string? UserId = null, long QuotaEpoch = 0, long? QuotaBytes = null, long UsedBytes = 0);

    public static int SyncUsers(string path, TextReader input, TextWriter output)
    {
        try
        {
            // Permit a full /16 snapshot without allocating the maximum for small updates.
            const int maxChars = 64 * 1024 * 1024;
            var text = new StringBuilder();
            var buffer = ArrayPool<char>.Shared.Rent(16384);
            try
            {
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (text.Length + count > maxChars) throw new InvalidDataException();
                    text.Append(buffer, 0, count);
                }
            }
            finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
            var options = NvpConfig.JsonOptions();
            options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            options.WriteIndented = false;
            var snapshot = JsonSerializer.Deserialize<PanelSnapshot>(text.ToString(), options) ?? throw new InvalidDataException();
            if (snapshot.Owner is null || !Regex.IsMatch(snapshot.Owner, @"\A[a-z0-9][a-z0-9-]{0,47}\z"))
                throw new InvalidDataException();
            NvpConfig config;
            if (snapshot.Action == "stats")
            {
                if (snapshot.Credentials is not null || snapshot.AllowEmpty || snapshot.Revision != 0)
                    throw new InvalidDataException();
                config = NvpConfig.Load(path);
                ValidateOwner(config, snapshot);
            }
            else
            {
                if (snapshot.Action is not (null or "sync") || snapshot.Revision < 1 || snapshot.Credentials is null ||
                    snapshot.Credentials.Length == 0 && !snapshot.AllowEmpty)
                    throw new InvalidDataException();
                config = Mutate(path, current =>
                {
                    Apply(current, snapshot);
                    return current;
                });
            }
            output.WriteLine(JsonSerializer.Serialize(Report(path, config, snapshot.Owner), options));
            return 0;
        }
        catch (Exception)
        {
            // Do not return credentials or JSON parse errors through the SSH boundary.
            output.WriteLine("""{"ok":false,"error":"sync_rejected"}""");
            return 1;
        }
    }

    private static bool Managed(string owner, string id)
        => id.StartsWith(owner + "-", StringComparison.Ordinal) && Guid.TryParseExact(id[(owner.Length + 1)..], "N", out _);

    private static NvpAddressPool ValidateOwner(NvpConfig config, PanelSnapshot snapshot)
    {
        if (config.Schema != "nvp-server-v1" || snapshot.Owner != config.PanelOwner ||
            snapshot.PoolCidr is not null && snapshot.PoolCidr != config.Tunnel.Cidr ||
            snapshot.ServerIp is not null && snapshot.ServerIp != config.Tunnel.ServerIp)
            throw new InvalidDataException();
        return NvpAddressPool.For(config.Tunnel);
    }

    private static void Apply(NvpConfig config, PanelSnapshot snapshot)
    {
        var pool = ValidateOwner(config, snapshot);
        if (snapshot.Revision <= config.PanelRevision) throw new InvalidDataException();
        var existing = config.Credentials.Where(x => Managed(snapshot.Owner, x.Id)).ToDictionary(x => x.Id);
        var keep = config.Credentials.Where(x => !Managed(snapshot.Owner, x.Id)).ToList();
        var ids = keep.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        ids.Add(config.CredentialId);
        var addresses = keep.Select(x => CredentialIp(x, config)).ToHashSet(StringComparer.Ordinal);
        addresses.Add(config.Tunnel.ClientIp);
        addresses.Add(config.Tunnel.ServerIp);

        // A v1 snapshot may still manage a v1 node. Once quotas are delegated,
        // a legacy or partial update cannot silently remove enforcement.
        bool v2 = config.PanelQuotas is not null || snapshot.Credentials!.Any(row => row.UserId is not null);
        var policies = config.PanelQuotas ?? new Dictionary<string, NvpQuotaPolicy>(StringComparer.Ordinal);
        var changes = new Dictionary<string, NvpQuotaPolicy>(StringComparer.Ordinal);
        foreach (var user in snapshot.Credentials!)
        {
            if (!Managed(snapshot.Owner, user.Id) || !ids.Add(user.Id) ||
                string.IsNullOrWhiteSpace(user.Name) || user.Name.Length > 128 || user.Name.Any(char.IsControl) ||
                Convert.FromBase64String(user.Key).Length != 32 || !pool.IsHost(user.ClientIp, managed: true) ||
                !addresses.Add(user.ClientIp) || user.QuotaBytes < 0 || user.QuotaEpoch < 0 || user.UsedBytes < 0)
                throw new InvalidDataException();
            if (!existing.TryGetValue(user.Id, out var item))
                item = new NvpCredential { Id = user.Id, CreatedAt = DateTimeOffset.UtcNow.ToString("O") };
            if (user.UserId is { } account)
            {
                if (!Regex.IsMatch(account, @"\A[a-zA-Z0-9_-]{1,128}\z") ||
                    item.UserId is not null && item.UserId != account)
                    throw new InvalidDataException();
                var policy = new NvpQuotaPolicy(user.QuotaEpoch, user.QuotaBytes, user.UsedBytes);
                if (changes.TryGetValue(account, out var other))
                {
                    if (other.QuotaBytes != policy.QuotaBytes || other.OtherBytes != policy.OtherBytes ||
                        other.QuotaEpoch != policy.QuotaEpoch) throw new InvalidDataException();
                    policy = other;
                }
                else if (policies.TryGetValue(account, out var previous))
                {
                    if (previous.QuotaEpoch > policy.QuotaEpoch) throw new InvalidDataException();
                    if (previous.QuotaEpoch == policy.QuotaEpoch)
                        policy = policy with { InitialUp = previous.InitialUp, InitialDown = previous.InitialDown };
                }
                if (item.UserId is null && policy.QuotaEpoch == 0)
                    policy = policy with { InitialUp = checked(policy.InitialUp + item.UplinkBytes),
                        InitialDown = checked(policy.InitialDown + item.DownlinkBytes) };
                changes[account] = policy;
                item.UserId = account;
            }
            else if (v2 || !user.Enabled || user.QuotaBytes is not null || user.UsedBytes != 0 || user.QuotaEpoch != 0)
                throw new InvalidDataException();
            item.Enabled = user.Enabled;
            item.Name = user.Name;
            item.ClientIp = user.ClientIp;
            item.Key = user.Key;
            item.ExpiresAt = user.ExpiresAt;
            keep.Add(item);
        }

        // Retain account history on revocation. A new credential for the same
        // user/period inherits the same usage even if every device was removed.
        foreach (var pair in changes) policies[pair.Key] = pair.Value;
        if (v2) config.PanelQuotas = policies;
        config.Credentials = keep;
        config.PanelRevision = snapshot.Revision;
    }

    private static object Report(string path, NvpConfig config, string owner)
    {
        var ledger = new NvpQuotaLedger(path, owner);
        var policies = config.PanelQuotas ?? new();
        var counters = policies.ToDictionary(pair => pair.Key, pair => ledger.Read(pair.Key, pair.Value, recovering: false));
        var users = policies.Select(pair =>
        {
            var account = counters[pair.Key];
            var policy = pair.Value;
            return new
            {
                user_id = pair.Key, policy.QuotaEpoch, policy.QuotaBytes,
                account.UplinkBytes, account.DownlinkBytes, recovery_hold_bytes = account.RecoveryHold,
                used_bytes = account.Used(policy), exhausted = account.Full(policy)
            };
        }).ToArray();
        var stats = config.Credentials.Where(c => Managed(owner, c.Id)).Select(c =>
        {
            var device = c.UserId is { } user ? counters[user].Devices.GetValueOrDefault(c.Id) : null;
            return new
            {
                c.Id, c.UserId,
                uplink_bytes = (c.UserId is { } id && policies[id].QuotaEpoch > 0 ? 0 : c.UplinkBytes) + (device?.UplinkBytes ?? 0),
                downlink_bytes = (c.UserId is { } identity && policies[identity].QuotaEpoch > 0 ? 0 : c.DownlinkBytes) + (device?.DownlinkBytes ?? 0),
                last_online_at = device?.LastOnlineAt ?? c.LastOnlineAt
            };
        }).ToArray();
        return new
        {
            ok = true, schema_version = 2, count = stats.Length, revision = config.PanelRevision,
            pool_cidr = config.Tunnel.Cidr, config.Tunnel.ServerIp, primary_ip = config.Tunnel.ClientIp, users, stats
        };
    }
}
