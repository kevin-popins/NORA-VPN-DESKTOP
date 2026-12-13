using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nvp;

// Policy lives in the atomic server profile. Traffic is written separately for
// each billing account, never by rewriting the entire credential set per packet.
internal sealed record NvpQuotaPolicy(long QuotaEpoch, long? QuotaBytes, long OtherBytes,
    long InitialUp = 0, long InitialDown = 0);

internal sealed class NvpQuotaLedger(string path, string owner)
{
    internal sealed class Counters
    {
        public long UplinkBytes { get; set; }
        public long DownlinkBytes { get; set; }
        public string LastOnlineAt { get; set; } = "";
    }

    internal sealed class Account
    {
        public long Epoch { get; set; }
        public long UplinkBytes { get; set; }
        public long DownlinkBytes { get; set; }
        public Dictionary<string, Counters> Devices { get; set; } = new(StringComparer.Ordinal);
        public long Reserved { get; set; }
        // On unclean termination an in-flight reservation is conservatively
        // held until period reset, but never billed as observed traffic.
        public long RecoveryHold { get; set; }
        public long? BlockedAt { get; set; }
        internal bool Dirty;
        internal bool StorageFailed;

        internal long Used(NvpQuotaPolicy policy)
            => checked(policy.OtherBytes + UplinkBytes + DownlinkBytes);

        internal long? LocalLimit(NvpQuotaPolicy policy)
            => policy.QuotaBytes is { } limit ? Math.Max(0, limit - policy.OtherBytes) : null;

        internal bool Full(NvpQuotaPolicy policy)
            => StorageFailed || policy.QuotaBytes is { } limit &&
               (Used(policy) >= limit || RecoveryHold >= limit - Used(policy) ||
                BlockedAt is { } previous && LocalLimit(policy) <= previous);
    }

    private readonly ConcurrentDictionary<string, Account> _users = new(StringComparer.Ordinal);
    private volatile IReadOnlyDictionary<string, NvpQuotaPolicy> _policies = new Dictionary<string, NvpQuotaPolicy>();
    private const int Reservation = 64 * 1024;

    private string DirectoryPath => path + ".traffic";
    private string FileName(string user)
        => Path.Combine(DirectoryPath, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner + "\0" + user))) + ".json");

    internal void Update(NvpConfig config)
    {
        if (config.PanelOwner != owner) throw new InvalidDataException("Profile owner changed.");
        _policies = config.PanelQuotas ?? new Dictionary<string, NvpQuotaPolicy>();
    }

    internal Account Read(string user, NvpQuotaPolicy policy, bool recovering)
    {
        var file = FileName(user);
        if (File.Exists(file))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var account = JsonSerializer.Deserialize<Account>(stream) ?? throw new InvalidDataException();
            if (account.Epoch > policy.QuotaEpoch || account.Reserved < 0 || account.RecoveryHold < 0 || account.UplinkBytes < 0 || account.DownlinkBytes < 0)
                throw new InvalidDataException();
            if (account.Epoch == policy.QuotaEpoch)
            {
                if (recovering && account.Reserved > 0)
                {
                    // A crash cannot make previously admitted bytes available again.
                    // Ordinary disconnect/flush releases all unused reservation.
                    account.RecoveryHold = checked(account.RecoveryHold + account.Reserved);
                    account.Reserved = 0;
                    account.Dirty = true;
                }
                return account;
            }
        }
        return new Account { Epoch = policy.QuotaEpoch, UplinkBytes = policy.InitialUp, DownlinkBytes = policy.InitialDown };
    }

    private Account Get(string user, NvpQuotaPolicy policy)
        => _users.GetOrAdd(user, _ => Read(user, policy, recovering: true));

    private static void ResetIfNeeded(Account account, NvpQuotaPolicy policy)
    {
        if (account.Epoch == policy.QuotaEpoch) return;
        if (account.Epoch > policy.QuotaEpoch) throw new InvalidDataException("Obsolete quota epoch.");
        account.Epoch = policy.QuotaEpoch;
        account.UplinkBytes = policy.InitialUp;
        account.DownlinkBytes = policy.InitialDown;
        account.Reserved = 0;
        account.RecoveryHold = 0;
        account.BlockedAt = null;
        account.Devices.Clear();
        account.Dirty = true;
    }

    internal bool Admit(NvpCredential credential, int up = 0, int down = 0)
    {
        if (credential.ExpiresAt <= DateTimeOffset.UtcNow || !credential.Enabled) return false;
        if (credential.UserId is not { } user) return true;
        try
        {
            if (!_policies.TryGetValue(user, out var initial)) return false;
            var account = Get(user, initial);
            lock (account)
            {
                if (!_policies.TryGetValue(user, out var policy)) return false;
                ResetIfNeeded(account, policy);
                if (account.Full(policy)) return false;
                var count = checked(up + down);
                var remaining = policy.QuotaBytes is { } limit ? limit - account.Used(policy) - account.RecoveryHold : long.MaxValue;
                if (remaining < count)
                {
                    account.BlockedAt = account.LocalLimit(policy);
                    account.Dirty = true;
                    Save(user, account, 0);
                    return false;
                }
                account.BlockedAt = null;
                if (policy.QuotaBytes is not null && count > 0 &&
                    (account.Reserved < count || account.Reserved > remaining))
                    Save(user, account, Math.Min(remaining, Math.Max(count, Reservation)));
                if (!account.Devices.TryGetValue(credential.Id, out var device))
                    account.Devices[credential.Id] = device = new();
                account.UplinkBytes = checked(account.UplinkBytes + up);
                account.DownlinkBytes = checked(account.DownlinkBytes + down);
                device.UplinkBytes = checked(device.UplinkBytes + up);
                device.DownlinkBytes = checked(device.DownlinkBytes + down);
                device.LastOnlineAt = DateTimeOffset.UtcNow.ToString("O");
                account.Reserved = Math.Max(0, account.Reserved - count);
                account.Dirty = true;
                if (remaining == count || count == 0)
                    Save(user, account, 0);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OverflowException or InvalidDataException)
        {
            return false;
        }
    }

    internal bool Available(NvpCredential credential)
    {
        if (credential.UserId is not { } user) return true;
        if (!_policies.TryGetValue(user, out var policy)) return false;
        try
        {
            var account = Get(user, policy);
            lock (account)
            {
                if (!_policies.TryGetValue(user, out policy)) return false;
                ResetIfNeeded(account, policy);
                return !account.Full(policy);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OverflowException or InvalidDataException)
        {
            return false;
        }
    }

    internal void Flush(string? user = null)
    {
        if (user is not null)
        {
            if (_users.TryGetValue(user, out var current)) FlushAccount(user, current);
            return;
        }
        foreach (var pair in _users) FlushAccount(pair.Key, pair.Value);
    }

    private void FlushAccount(string user, Account account)
    {
        lock (account)
        {
            if (!account.Dirty && account.Reserved == 0 && !account.StorageFailed) return;
            try { Save(user, account, 0); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                account.StorageFailed = true;
                Console.Error.WriteLine("[server] user traffic checkpoint failed; suspending quota access");
            }
        }
    }

    private void Save(string user, Account account, long reserved)
    {
        account.StorageFailed = true;
        var directory = DirectoryPath;
        if (!Directory.Exists(directory))
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var target = FileName(user);
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        account.Reserved = reserved;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                JsonSerializer.Serialize(stream, account);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, target, true);
            account.Dirty = false;
            account.StorageFailed = false;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
