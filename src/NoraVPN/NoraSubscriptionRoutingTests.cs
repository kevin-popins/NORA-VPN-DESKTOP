#if WINDOWS
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nvp;

// Configuration semantics only: no process, interface enumeration, resolver,
// socket, service, tunnel, route or system-setting calls are made here.
internal static class NoraSubscriptionRoutingTests
{
    internal static int Run(TextWriter output)
    {
        try
        {
            var supplied = new[] { "ozon.ru", "wildberries.ru", "wbbasket.ru", "wb.ru", "yandex.ru", "ozonusercontent.com", "wbstatic.net" };
            var hosts = new[] { "ozon.ru", "cdn.ozon.ru", "www.wildberries.ru", "basket-01.wbbasket.ru", "wb.ru", "music.yandex.ru", "cdn.ozonusercontent.com", "images.wbstatic.net" };
            var routing = new
            {
                rules = new object[]
                {
                    // This catch-all deliberately precedes exceptions in input.
                    new { type = "field", ip = new[] { "0.0.0.0/0" }, outboundTag = "canada-vpn" },
                    new { type = "field", domain = supplied.Select(domain => "domain:" + domain).ToArray(), outboundTag = "direct" },
                    new { type = "field", domain = new[] { "domain:blocked.ozon.ru" }, outboundTag = "block" }
                }
            };
            var payload = JsonSerializer.Serialize(new
            {
                remarks = "Synthetic routing fixture",
                dns = new
                {
                    servers = new object[]
                    {
                        new { address = "https://9.9.9.9/dns-query", domains = new[] { "regexp:.*" } },
                        new { address = "https+local://77.88.8.8/dns-query", domains = new[] { "full:regional-override.ozon.ru" } },
                        "https://1.1.1.1/dns-query"
                    }
                },
                routing,
                outbounds = new[] { new
                {
                    protocol = "vless", tag = "canada-vpn",
                    settings = new { address = "198.51.100.20", port = 443, id = "provider-custom-fixture" },
                    streamSettings = new { network = "tcp", security = "tls" }
                } }
            });
            var server = NoraSubscriptionStore.ParsePayload(payload, "https://subscription.example.test/routing-fixture", new Dictionary<string, string>(), _ => { }).Servers.Single();
            var before = server.RawConfigJson;
            foreach (var generated in new[]
            {
                NoraSubscriptionStore.BuildXrayTunFrontendConfig(20808, server, "Synthetic-Xray-Tun"),
                NoraSubscriptionStore.BuildSingBoxConfig(server)
            })
            {
                using var document = JsonDocument.Parse(generated);
                var root = document.RootElement;
                Require(Routing(root, "blocked.ozon.ru") == "reject", "blocked route precedes regional direct");
                Require(Dns(root, "blocked.ozon.ru") == "reject", "blocked DNS never queries a resolver");
                foreach (var host in hosts)
                    Require(Routing(root, host) == "direct" && Dns(root, host) == "local", "supplied marketplace/regional suffix uses direct and regional DNS");
                foreach (var host in new[] { "ozon.ru.evil.example", "evilwildberries.ru", "evilwbbasket.ru", "other.example.test" })
                    Require(Routing(root, host) == "proxy" && Dns(root, host) == "provider-dns-1", "suffix boundary and VPN DNS catch-all");
                Require(Dns(root, "regional-override.ozon.ru") == "provider-dns-2", "specific provider resolver is preserved");
                var rules = root.GetProperty("route").GetProperty("rules").EnumerateArray().ToArray();
                Require(rules[0].GetProperty("action").GetString() == "sniff" &&
                    rules[1].GetProperty("action").GetString() == "hijack-dns" && rules[1].GetProperty("port").GetInt32() == 53 &&
                    root.GetProperty("dns").GetProperty("reverse_mapping").GetBoolean(), "sniffing, DNS hijack and reverse mapping are present");
                Require(root.GetProperty("dns").GetProperty("servers").EnumerateArray().Where(item => item.GetProperty("tag").GetString() != "local")
                    .All(item => item.GetProperty("detour").GetString() == "proxy"), "nonregional DNS egress is the selected VPN");
            }
            Require(server.RawConfigJson == before && server.Uuid == "provider-custom-fixture", "raw transport and custom identity unchanged");

            var tunnel = new NvpTunnelConfig { InterfaceName = "KRot-Fixture", ClientIp = "10.66.0.10", Dns = ["10.66.0.1"] };
            var split = new NoraRoutePolicy();
            split.Direct.DomainSuffixes.AddRange(supplied);
            split.Direct.IpCidrs.Add("203.0.113.0/24");
            split.Block.DomainSuffixes.Add("blocked.ozon.ru");
            using var krot = JsonDocument.Parse(NoraKrotSubscriptionCore.BuildRouter(tunnel, split, "Physical fixture"));
            foreach (var host in hosts)
                Require(Routing(krot.RootElement, host) == "direct" && Dns(krot.RootElement, host) == "regional", "KRot supplied regional direct/DNS pair");
            Require(Routing(krot.RootElement, "blocked.ozon.ru") == "reject" && Dns(krot.RootElement, "blocked.ozon.ru") == "reject", "KRot block wins");
            Require(Routing(krot.RootElement, "ordinary.ru") == "krot" && Dns(krot.RootElement, "ordinary.ru") == "tunnel", "unsupplied Russian domain is not invented as direct");
            Require(Routing(krot.RootElement, "other.example.test", "203.0.113.9") == "direct" &&
                Routing(krot.RootElement, "other.example.test", "198.51.100.9") == "krot", "explicit IP direct split and VPN fallback");
            using var full = JsonDocument.Parse(NoraKrotSubscriptionCore.BuildRouter(tunnel, new NoraRoutePolicy(), "Physical fixture"));
            foreach (var host in hosts.Append("ordinary.ru"))
                Require(Routing(full.RootElement, host) == "krot" && Dns(full.RootElement, host) == "tunnel", "empty KRot direct policy remains full tunnel");
            var vpn = full.RootElement.GetProperty("outbounds")[0];
            Require(vpn.GetProperty("bind_interface").GetString() == tunnel.InterfaceName && vpn.GetProperty("inet4_bind_address").GetString() == tunnel.ClientIp &&
                full.RootElement.GetProperty("dns").GetProperty("servers")[0].GetProperty("detour").GetString() == "krot", "KRot default route/resolver retain selected interface binding");
            using var discord = JsonDocument.Parse(NoraDiscordRouting.BuildForInterface("KRot-Fixture", "Physical fixture", "Synthetic-Discord-Tun"));
            Require(discord.RootElement.GetProperty("route").GetProperty("final").GetString() == "direct" &&
                discord.RootElement.GetProperty("route").GetProperty("rules")[0].GetProperty("process_name").GetArrayLength() == NoraDiscordRouting.ProcessNames.Length,
                "selective Discord route stays separate from provider full/split mode");
            output.WriteLine("SUBSCRIPTION ROUTING PASS: config-only; full/split; block/direct/VPN first match; supplied marketplaces; scoped/catch-all DNS; sniff/reverse map; legacy frontend parity; no runtime operations");
            return 0;
        }
        catch (Exception exception) { output.WriteLine("SUBSCRIPTION ROUTING FAIL: " + exception.GetType().Name + ": " + exception.Message); return 1; }
    }

    private static string Routing(JsonElement root, string host, string ip = "198.51.100.42")
    {
        foreach (var rule in root.GetProperty("route").GetProperty("rules").EnumerateArray())
        {
            var action = rule.GetProperty("action").GetString();
            if (action is "sniff" or "hijack-dns" || rule.TryGetProperty("ip_version", out _)) continue;
            if (Matches(rule, host, ip)) return action == "reject" ? "reject" : rule.GetProperty("outbound").GetString()!;
        }
        return root.GetProperty("route").GetProperty("final").GetString()!;
    }
    private static string Dns(JsonElement root, string host)
    {
        var dns = root.GetProperty("dns");
        if (dns.TryGetProperty("rules", out var rules))
            foreach (var rule in rules.EnumerateArray())
                if (Matches(rule, host, "198.51.100.42"))
                    return rule.TryGetProperty("action", out var action) && action.GetString() == "reject" ? "reject" : rule.GetProperty("server").GetString()!;
        return dns.GetProperty("final").GetString()!;
    }
    private static bool Matches(JsonElement rule, string host, string ip)
    {
        bool Any(string name, Func<string, bool> predicate) => rule.TryGetProperty(name, out var values) && values.EnumerateArray().Any(value => predicate(value.GetString()!));
        return Any("domain", value => host.Equals(value, StringComparison.OrdinalIgnoreCase)) ||
            Any("domain_suffix", value => value.StartsWith('.') ? host.EndsWith(value, StringComparison.OrdinalIgnoreCase) : host.Equals(value, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + value, StringComparison.OrdinalIgnoreCase)) ||
            Any("domain_keyword", value => host.Contains(value, StringComparison.OrdinalIgnoreCase)) ||
            Any("domain_regex", value => Regex.IsMatch(host, value, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))) ||
            Any("ip_cidr", value => IPNetwork.TryParse(value, out var network) && network.Contains(IPAddress.Parse(ip)));
    }
    private static void Require(bool condition, string stage)
    {
        if (!condition) throw new InvalidOperationException(stage);
    }
}
#endif
