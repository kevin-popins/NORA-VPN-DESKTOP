using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nvp;

// A node must explicitly delegate one credential namespace in its local profile.
// The control plane sends the complete desired set. It never writes the profile itself.
internal static partial class NvpProfileStore
{
    private sealed record PanelSnapshot(string Owner, long Revision, bool AllowEmpty, PanelUser[] Credentials);
    private sealed record PanelUser(string Id, string Key, string Name, bool Enabled, string ClientIp, DateTimeOffset? ExpiresAt);

    public static int SyncUsers(string path, TextReader input, TextWriter output)
    {
        try
        {
            var buffer = new char[512 * 1024 + 1];
            int length = input.ReadBlock(buffer, 0, buffer.Length);
            if (length == buffer.Length)
                throw new InvalidDataException();
            var options = NvpConfig.JsonOptions();
            options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            options.WriteIndented = false;
            var snapshot = JsonSerializer.Deserialize<PanelSnapshot>(buffer.AsSpan(0, length), options)
                ?? throw new InvalidDataException();
            if (snapshot.Owner is null || !Regex.IsMatch(snapshot.Owner, @"\A[a-z0-9][a-z0-9-]{0,47}\z") ||
                snapshot.Revision < 1 || snapshot.Credentials is null || snapshot.Credentials.Length > 241 ||
                (snapshot.Credentials.Length == 0 && !snapshot.AllowEmpty))
                throw new InvalidDataException();

            var result = Mutate(path, config =>
            {
                if (config.Schema != "nvp-server-v1" || snapshot.Owner != config.PanelOwner ||
                    snapshot.Revision <= config.PanelRevision)
                    throw new InvalidDataException();

                var prefix = snapshot.Owner + "-";
                bool Managed(string id) => id.StartsWith(prefix, StringComparison.Ordinal)
                    && Guid.TryParseExact(id[prefix.Length..], "N", out _);
                var existing = config.Credentials.Where(x => Managed(x.Id)).ToDictionary(x => x.Id);
                var keep = config.Credentials.Where(x => !Managed(x.Id)).ToList();
                var ids = keep.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
                ids.Add(config.CredentialId);
                var addresses = keep.Select(x => CredentialIp(x, config)).ToHashSet(StringComparer.Ordinal);
                addresses.Add(config.Tunnel.ClientIp);
                addresses.Add(config.Tunnel.ServerIp);
                if (!config.Tunnel.Cidr.EndsWith("/24", StringComparison.Ordinal) ||
                    !IPAddress.TryParse(config.Tunnel.Cidr[..^3], out var network) ||
                    network.GetAddressBytes() is not [_, _, _, 0])
                    throw new InvalidDataException();

                var managed = new List<NvpCredential>();
                foreach (var user in snapshot.Credentials)
                {
                    if (!user.Enabled || !Managed(user.Id) || !ids.Add(user.Id) ||
                        string.IsNullOrWhiteSpace(user.Name) || user.Name.Length > 128 || user.Name.Any(char.IsControl) ||
                        Convert.FromBase64String(user.Key).Length != 32 ||
                        !IPAddress.TryParse(user.ClientIp, out var address) || address.ToString() != user.ClientIp ||
                        address.GetAddressBytes() is not [_, _, _, >= 10 and <= 250] ||
                        !address.GetAddressBytes().AsSpan(0, 3).SequenceEqual(network.GetAddressBytes().AsSpan(0, 3)) ||
                        !addresses.Add(user.ClientIp))
                        throw new InvalidDataException();

                    if (!existing.TryGetValue(user.Id, out var item))
                        item = new NvpCredential { Id = user.Id, CreatedAt = DateTimeOffset.UtcNow.ToString("O") };
                    item.Enabled = true;
                    item.Name = user.Name;
                    item.ClientIp = user.ClientIp;
                    item.Key = user.Key;
                    item.ExpiresAt = user.ExpiresAt;
                    managed.Add(item);
                }

                config.Credentials = [.. keep, .. managed];
                config.PanelRevision = snapshot.Revision;
                return new
                {
                    ok = true, count = managed.Count, revision = snapshot.Revision,
                    stats = managed.Select(x => new { x.Id, x.UplinkBytes, x.DownlinkBytes, x.LastOnlineAt }).ToArray()
                };
            });
            output.WriteLine(JsonSerializer.Serialize(result, options));
            return 0;
        }
        catch (Exception)
        {
            // Neither parse diagnostics nor filesystem errors should disclose credential material over SSH.
            output.WriteLine("""{"ok":false,"error":"sync_rejected"}""");
            return 1;
        }
    }
}
