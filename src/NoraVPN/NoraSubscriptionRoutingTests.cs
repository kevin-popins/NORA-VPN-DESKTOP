#if WINDOWS
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nvp;

// Default: configuration semantics only, without runtime networking/processes.
// Explicit validateCoreSyntax opts into bundled core check commands, never start.
internal static class NoraSubscriptionRoutingTests
{
    internal static int Run(TextWriter output, bool validateCoreSyntax = false)
    {
        try
        {
            var emitted = new List<string>();
            var xrayChecks = new List<string>();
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
                emitted.Add(generated);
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
            emitted.AddRange(VerifyOverlappingExceptions());
            emitted.Add(VerifyLargePolicy(output));
            emitted.AddRange(VerifySecuritySchemas(xrayChecks));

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
            if (validateCoreSyntax)
            {
                CheckSyntheticConfigs(emitted);
                foreach (var config in xrayChecks) Require(NoraSubscriptionStore.ValidateXrayConfigSyntax(config), "native Xray configuration validation");
            }
            output.WriteLine($"SUBSCRIPTION ROUTING PASS: full/split; bidirectional narrow direct/VPN domain+IP exceptions; actual outbound tags; block/scoped DNS; stable legacy identity; supplied marketplaces; sniff/reverse map; core_syntax={(validateCoreSyntax ? "validated" : "skipped")}");
            return 0;
        }
        catch (Exception exception) { output.WriteLine("SUBSCRIPTION ROUTING FAIL: " + exception.GetType().Name + ": " + exception.Message); return 1; }
    }

    private static IReadOnlyList<string> VerifyOverlappingExceptions()
    {
        var emitted = new List<string>();
        var payload = JsonSerializer.Serialize(new
        {
            remarks = "Synthetic overlapping rules",
            dns = new
            {
                servers = new object[]
                {
                    new { address = "https://9.9.9.9/dns-query", domains = new[] { "domain:ru" } },
                    new { address = "https://77.88.8.8/dns-query", domains = new[] { "full:dns-exception.cdn.ozon.ru" } },
                    new { address = "https://1.1.1.1/dns-query", domains = new[] { "regexp:.*" } }
                }
            },
            routing = new
            {
                rules = new object[]
                {
                    new { type = "field", ip = new[] { "0.0.0.0/0" }, outboundTag = "direct" },
                    new { type = "field", domain = new[] { "domain:ru", "domain:cdn.ozon.ru", "domain:images.wbstatic.net" }, outboundTag = "proxy" },
                    new { type = "field", ip = new[] { "203.0.0.0/16" }, outboundTag = "proxy" },
                    new { type = "field", domain = new[] { "full:vpn.ozon.ru" }, outboundTag = "direct" },
                    new { type = "field", ip = new[] { "203.0.113.0/24" }, outboundTag = "direct" },
                    new { type = "field", domain = new[] { "domain:blocked.vpn.ozon.ru" }, outboundTag = "bypass" },
                    new { type = "field", ip = new[] { "203.0.113.9/32" }, outboundTag = "bypass" }
                }
            },
            // Deliberately misleading tag names. Actual protocol is authority.
            outbounds = new object[]
            {
                new { protocol = "vless", tag = "direct", settings = new { address = "198.51.100.40", port = 443, id = "stable-custom-identity" }, streamSettings = new { network = "tcp", security = "tls" } },
                new { protocol = "freedom", tag = "proxy" },
                new { protocol = "blackhole", tag = "bypass" }
            }
        });
        const string source = "https://subscription.example.test/overlap-fixture";
        var parsed = NoraSubscriptionStore.ParsePayload(payload, source, new Dictionary<string, string>(), _ => { }).Servers.Single();
        var raw = parsed.RawConfigJson;
        var identity = NoraSubscriptionStore.RuntimeIdentity(parsed);
        var cachedLegacyShape = NoraSubscriptionStore.ParsePayload(raw, source, new Dictionary<string, string>(), _ => { }).Servers.Single();
        Require(parsed.Id == cachedLegacyShape.Id && identity == NoraSubscriptionStore.RuntimeIdentity(cachedLegacyShape) &&
            !NoraSubscriptionStore.SameRuntimeConnection(parsed, cachedLegacyShape), "entry ID remains stable while execution-policy changes are detectable");
        var reloaded = JsonSerializer.Deserialize<NoraSubscriptionServer>(JsonSerializer.Serialize(parsed))!;
        Require(NoraSubscriptionStore.SameRuntimeConnection(parsed, reloaded), "persisted routing context does not create a spurious runtime change");
        foreach (var server in new[] { parsed, reloaded })
        foreach (var generated in new[]
        {
            NoraSubscriptionStore.BuildXrayTunFrontendConfig(20808, server, "Synthetic-overlap"),
            NoraSubscriptionStore.BuildSingBoxConfig(server)
        })
        {
            emitted.Add(generated);
            using var document = JsonDocument.Parse(generated);
            var root = document.RootElement;
            Require(Routing(root, "vpn.ozon.ru") == "proxy" && Dns(root, "vpn.ozon.ru") == "provider-dns-1", "narrow VPN exception wins broad direct RU including DNS");
            Require(Routing(root, "cdn.ozon.ru") == "direct" && Dns(root, "cdn.ozon.ru") == "local", "narrow direct service wins provider parent DNS and VPN catch-all");
            Require(Routing(root, "images.wbstatic.net") == "direct" && Dns(root, "images.wbstatic.net") == "local", "explicit WB CDN stays direct before broad VPN/DNS fallback");
            Require(Dns(root, "dns-exception.cdn.ozon.ru") == "provider-dns-2", "more-specific provider DNS exception retained");
            Require(Routing(root, "blocked.vpn.ozon.ru") == "reject" && Dns(root, "blocked.vpn.ozon.ru") == "reject", "actual blackhole protocol wins misleading bypass tag");
            Require(Routing(root, "no-sni.example", "203.0.113.10") == "proxy" && Routing(root, "no-sni.example", "203.0.1.10") == "direct" &&
                Routing(root, "no-sni.example", "203.0.113.9") == "reject", "narrow VPN IP/direct IP and absolute block priority");
            Require(Routing(root, "unlisted.example", "198.51.100.10") == "proxy", "actual VLESS tag named direct remains full VPN fallback");
            Require(!generated.Contains("RoutingOutboundProtocols", StringComparison.OrdinalIgnoreCase), "local tag map is not forwarded into core config");
        }
        Require(parsed.RawConfigJson == raw && parsed.Uuid == "stable-custom-identity" && NoraSubscriptionStore.RuntimeIdentity(parsed) == identity,
            "routing compilation never rewrites raw credentials or unchanged IDs");
        return emitted;
    }

    private static string VerifyLargePolicy(TextWriter output)
    {
        const int count = 10_000;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var payload = JsonSerializer.Serialize(new
        {
            dns = new { servers = new[] { new { address = "https://9.9.9.9/dns-query", domains = new[] { "domain:example.test" } } } },
            routing = new
            {
                rules = new[]
                {
                    new { type = "field", domain = Enumerable.Range(0, count).Select(index => "domain:market-" + index + ".example.test").ToArray(), outboundTag = "direct" },
                    new { type = "field", domain = Enumerable.Range(0, count).Select(index => "full:vpn.market-" + index + ".example.test").ToArray(), outboundTag = "proxy" }
                }
            },
            outbounds = new[] { new { protocol = "vless", tag = "proxy", settings = new { address = "198.51.100.40", port = 443, id = "large-custom-fixture" }, streamSettings = new { network = "tcp", security = "tls" } } }
        });
        var server = NoraSubscriptionStore.ParsePayload(payload, "https://subscription.example.test/large-fixture", new Dictionary<string, string>(), _ => { }).Servers.Single();
        var generated = NoraSubscriptionStore.BuildXrayTunFrontendConfig(20808, server, "Synthetic-large");
        using var document = JsonDocument.Parse(generated);
        var root = document.RootElement;
        Require(Routing(root, "vpn.market-9999.example.test") == "proxy" && Dns(root, "vpn.market-9999.example.test") == "provider-dns-1" &&
            Routing(root, "www.market-9999.example.test") == "direct" && Dns(root, "www.market-9999.example.test") == "local", "large policy keeps narrow exceptions and regional DNS");
        var routeCount = root.GetProperty("route").GetProperty("rules").GetArrayLength();
        var dnsCount = root.GetProperty("dns").GetProperty("rules").GetArrayLength();
        Require(routeCount < 20 && dnsCount < 20, "adjacent equal actions are arrays, not per-domain JSON objects");
        output.WriteLine($"ROUTING LARGE FIXTURE: direct={count}; explicit_vpn={count}; route_rules={routeCount}; dns_rules={dnsCount}; elapsed_ms={started.ElapsedMilliseconds}");
        return generated;
    }

    private static IReadOnlyList<string> VerifySecuritySchemas(List<string> xrayChecks)
    {
        var emitted = new List<string>();
        foreach (var mode in new[] { "none", "tls", "reality" })
        {
            var server = new NoraSubscriptionServer
            {
                Id = "security-" + mode, Host = "198.51.100.40", Port = 443, Protocol = "VLESS", Network = "tcp", Security = mode,
                Uuid = "11111111-1111-4111-8111-111111111111", Sni = "fixture.example.test", Fingerprint = "firefox",
                PublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
                ShortId = "0123456789abcdef"
            };
            var before = JsonSerializer.Serialize(server);
            var xray = NoraSubscriptionStore.BuildXrayConfig(server);
            var singBox = NoraSubscriptionStore.BuildSingBoxConfig(server);
            var frontend = NoraSubscriptionStore.BuildXrayTunFrontendConfig(20808, server, "Synthetic-security-" + mode);
            using var xrayJson = JsonDocument.Parse(xray);
            using var singBoxJson = JsonDocument.Parse(singBox);
            var xrayOutbound = xrayJson.RootElement.GetProperty("outbounds")[0];
            var nativeOutbound = singBoxJson.RootElement.GetProperty("outbounds")[0];
            Require(xrayOutbound.GetProperty("streamSettings").GetProperty("security").GetString() == mode &&
                nativeOutbound.GetProperty("uuid").GetString() == server.Uuid, "security mode and user identity remain exact");
            if (mode == "none") Require(!nativeOutbound.TryGetProperty("tls", out _), "unencrypted VLESS does not acquire TLS/Reality");
            else
            {
                var tls = nativeOutbound.GetProperty("tls");
                Require(tls.GetProperty("enabled").GetBoolean() && tls.GetProperty("server_name").GetString() == server.Sni,
                    "TLS settings preserved");
                Require(tls.TryGetProperty("reality", out var reality) == (mode == "reality"), "Reality is enabled only for Reality");
                if (mode == "reality") Require(reality.GetProperty("public_key").GetString() == server.PublicKey &&
                    reality.GetProperty("short_id").GetString() == server.ShortId, "Reality public settings unchanged");
            }
            Require(JsonSerializer.Serialize(server) == before, "building either schema never mutates profile material");
            xrayChecks.Add(xray);
            emitted.Add(singBox);
            emitted.Add(frontend);
        }
        return emitted;
    }

    private static void CheckSyntheticConfigs(IEnumerable<string> configs)
    {
        var root = Path.Combine(NoraSelfTestPaths.BaseDirectory, "nora-routing-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var index = 0;
            foreach (var config in configs)
            {
                var path = Path.Combine(root, "synthetic-" + index++ + ".json");
                File.WriteAllText(path, config);
                NoraDiscordRouting.CheckConfigAsync(path, TimeSpan.FromSeconds(30), CancellationToken.None, discordMode: false).GetAwaiter().GetResult();
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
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
