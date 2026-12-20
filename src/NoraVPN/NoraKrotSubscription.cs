#if WINDOWS
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nvp;

// A subscription key is owned by its provider. Never send it through the
// standalone importer (which writes a profile and changes the active selection).
internal sealed class NoraKrotSubscription
{
    private static readonly byte[] Entropy = "nora-krot-subscription-v1"u8.ToArray();
    public string ProfileIdentity { get; set; } = "";
    public string Revision { get; set; } = "";
    public string ProtectedPayload { get; set; } = "";

    internal static NoraSubscriptionServer Parse(string key)
    {
        if (key.Length is < 7 or > 1_398_108 || !key.StartsWith("nora1.", StringComparison.Ordinal) ||
            key.AsSpan(6).ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_"))
            throw Invalid();
        var base64 = key[6..].Replace('-', '+').Replace('_', '/');
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '=')); }
        catch (FormatException) { throw Invalid(); }
        try
        {
            var (config, name, policy) = Decode(bytes);
            var endpoint = config.Servers.Single();
            return new NoraSubscriptionServer
            {
                Name = name,
                Protocol = "KRot",
                Host = endpoint.Address,
                Port = endpoint.Port,
                Network = "tcp",
                Security = "tls",
                Sni = endpoint.TlsName,
                Fingerprint = "",
                RuleCount = policy.DirectMatcherCount + policy.Block.DomainSuffixes.Count,
                Krot = new NoraKrotSubscription
                {
                    ProfileIdentity = Digest(Encoding.UTF8.GetBytes(config.ProfileId)),
                    Revision = Digest(bytes),
                    ProtectedPayload = Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser))
                }
            };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static NvpConfig LoadCurrentProfile(string path, string expectedRevision)
    {
        if (!File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "subscription.json")) ||
            !NoraSubscriptionStore.TryLoadServer(path, out var server) || server.Krot is null ||
            server.Krot.Revision != expectedRevision || !NoraSubscriptionStore.IsUsableServer(server))
            throw Invalid();
        return server.Krot.Open(server).Config;
    }

    internal (NvpConfig Config, NoraRoutePolicy Policy) Open(NoraSubscriptionServer server)
    {
        byte[] bytes;
        try
        {
            bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedPayload), Entropy, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentNullException)
        {
            throw Invalid();
        }
        try
        {
            var (config, _, policy) = Decode(bytes);
            var endpoint = config.Servers.Single();
            if (Digest(bytes) != Revision || Digest(Encoding.UTF8.GetBytes(config.ProfileId)) != ProfileIdentity ||
                endpoint.Address != server.Host || endpoint.Port != server.Port || endpoint.TlsName != server.Sni)
                throw Invalid();
            return (config, policy);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static (NvpConfig Config, string Name, NoraRoutePolicy Policy) Decode(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            var name = root.GetProperty("display_name").GetString();
            var id = root.GetProperty("profile_id").GetString();
            var tunnel = root.GetProperty("tunnel");
            var endpoint = root.GetProperty("server");
            if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl) ||
                root.GetProperty("transport_profile").GetString() != "tls_http_cover_v1" ||
                !IsIpv4(endpoint.GetProperty("host").GetString()) ||
                endpoint.GetProperty("port").GetInt32() is < 1 or > 65535 ||
                !IsHostname(endpoint.GetProperty("tls_name").GetString()) ||
                !IsIpv4(tunnel.GetProperty("client_ip").GetString()) ||
                !IsIpv4(tunnel.GetProperty("server_ip").GetString()) ||
                !IsCidr(tunnel.GetProperty("cidr").GetString()) ||
                tunnel.GetProperty("dns").GetArrayLength() is < 1 or > 8)
                throw Invalid();

            var config = NoraProfileImporter.ParseKrotProfile(root);
            if (!IsHostname(config.Servers[0].CoverHost) ||
                string.IsNullOrWhiteSpace(config.CredentialId) || config.CredentialId.Any(char.IsControl) ||
                Convert.FromBase64String(config.CredentialKey).Length != 32 ||
                !tunnel.GetProperty("dns").EnumerateArray().All(item => IsIpv4(item.GetString())) ||
                NvpProfileLinter.HasErrors(config))
                throw Invalid();

            var routing = root.GetProperty("routing");
            var domains = routing.GetProperty("direct_domains");
            var networks = routing.GetProperty("direct_ips");
            if (domains.GetArrayLength() > 32768 || networks.GetArrayLength() > 32768) throw Invalid();
            // Routing is explicit provider policy. Empty direct collections mean
            // full tunnel; the client must not silently add regional bypasses.
            var allowedTopLevel = new HashSet<string>(StringComparer.Ordinal) { "ru", "su", "xn--p1ai" };
            var suffixes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in domains.EnumerateArray())
            {
                var value = item.GetString();
                if (string.IsNullOrWhiteSpace(value)) throw Invalid();
                var suffix = new IdnMapping().GetAscii(value).ToLowerInvariant();
                if (!IsHostname(suffix) || !suffix.Contains('.') && !allowedTopLevel.Contains(suffix)) throw Invalid();
                suffixes.Add(suffix);
            }
            var policy = new NoraRoutePolicy();
            policy.Direct.DomainSuffixes.AddRange(suffixes);
            if (routing.TryGetProperty("blocked_domains", out var blocked))
            {
                if (blocked.GetArrayLength() > 32768) throw Invalid();
                foreach (var item in blocked.EnumerateArray())
                {
                    var suffix = new IdnMapping().GetAscii(item.GetString() ?? "").ToLowerInvariant();
                    if (!suffix.Contains('.') || !IsHostname(suffix)) throw Invalid();
                    policy.Block.DomainSuffixes.Add(suffix);
                }
            }
            long count = 0;
            foreach (var item in networks.EnumerateArray())
            {
                var cidr = item.GetString();
                if (!IsCidr(cidr)) throw Invalid();
                count += 1L << (32 - int.Parse(cidr!.Split('/')[1], CultureInfo.InvariantCulture));
                if (count > 1L << 28) throw Invalid();
                policy.Direct.IpCidrs.Add(cidr);
            }
            return (config, name, policy);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or ArgumentException or OverflowException)
        {
            // Neither credentials nor reflected JSON values belong in errors.
            throw Invalid();
        }
    }

    private static bool IsHostname(string? value)
        => value is { Length: > 0 and <= 253 } && value.Split('.').All(label =>
            label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));

    private static bool IsIpv4(string? value)
        => IPAddress.TryParse(value, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
           ip.ToString() == value && !IPAddress.IsLoopback(ip) && ip.GetAddressBytes()[0] is > 0 and < 224;

    private static bool IsCidr(string? value)
        => value?.Split('/') is [var address, var prefix] && IsIpv4(address) &&
           int.TryParse(prefix, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) && bits is >= 8 and <= 32 &&
           IPNetwork.TryParse(value, out _);

    private static NoraAppException Invalid() => new("NORA-SUB-4004", "A KRot subscription entry is invalid or has changed. Refresh the subscription.");
}
#endif
