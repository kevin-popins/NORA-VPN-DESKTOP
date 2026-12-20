#if WINDOWS
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Nvp;

internal static class NoraKrotSubscriptionTests
{
    internal static int Run(TextWriter output, bool validateCoreSyntax = false)
    {
        const string url = "https://panel.example.test/sub/test";
        var root = Path.Combine(NoraSelfTestPaths.BaseDirectory, "nora-krot-" + Guid.NewGuid().ToString("N"));
        var priorRoot = Environment.GetEnvironmentVariable("NORA_DATA_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("NORA_DATA_ROOT", root);
            string Key(string name, byte version = 1, string ip = "203.0.113.0/24", string host = "198.51.100.91", bool fullTunnel = false) =>
                "nora1." + NoraSubscriptionMetadata.Encode(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "nora-connection-key-v1", transport_profile = "tls_http_cover_v1",
                    profile_id = "stable-fixture", display_name = name,
                    credentials = new { credential_id = "test-credential", credential_key = Convert.ToBase64String(Enumerable.Repeat(version, 32).ToArray()) },
                    server = new { host, port = 443, tls_name = "test.example.org", cover_host = "test.example.org" },
                    tunnel = new { client_ip = version == 1 ? "10.66.0.10" : "10.66.1.10", server_ip = "10.66.0.1",
                        cidr = version == 1 ? "10.66.0.0/24" : "10.66.0.0/16", dns = new[] { "1.1.1.1" } },
                    routing = new { direct_domains = fullTunnel ? Array.Empty<string>() : new[] { "ru", "su", "xn--p1ai", "yandex.com" }, direct_ips = fullTunnel ? Array.Empty<string>() : new[] { ip },
                        blocked_domains = new[] { "blocked.ru", "deny.yandex.com" } }
                }));
            object xray = new
            {
                remarks = "🇩🇪 Germany", outbounds = new[] { new
                {
                    protocol = "vless", settings = new { address = "198.51.100.12", port = 443, id = "11111111-1111-4111-8111-111111111111" },
                    streamSettings = new { network = "tcp", security = "tls" }
                }}
            };
            var key = Key("🇳🇱 Netherlands");
            const string legacyLink = "vless://11111111-1111-4111-8111-111111111111@198.51.100.12:443?security=tls&type=ws&path=%2Flegacy#Legacy";
            foreach (var legacyBody in new[] { legacyLink, Convert.ToBase64String(Encoding.UTF8.GetBytes(legacyLink)), JsonSerializer.Serialize(new[] { xray }) })
            {
                var legacy = NoraSubscriptionStore.ParsePayload(legacyBody, url, new Dictionary<string, string>(), _ => { });
                Require(legacy.Servers.Count == 1 && legacy.Servers[0].Krot is null && NoraSubscriptionStore.IsUsableServer(legacy.Servers[0]), "legacy URI/base64/JSON stays Xray");
            }
            var log = new List<string>();
            var handler = new Handler();
            using var http = new HttpClient(handler);
            NoraSubscriptionInfo Fetch(params object[] entries)
            {
                handler.Body = JsonSerializer.Serialize(entries);
                return NoraSubscriptionStore.FetchUrlCandidateAsync(http, new Uri(url), log.Add, "fixture", "Desktop").GetAwaiter().GetResult();
            }

            var mixed = Fetch(xray, key, key);
            Require(handler.Calls == 1 && handler.Negotiated && mixed.Servers.Count == 2, "one request, capabilities, deduplication");
            var original = NoraSubscriptionStore.Store(mixed, url);
            var first = original.Servers[1];
            NoraAppState.SaveActiveProfilePath(first.LocalPath);
            Require(first.Protocol == "KRot" && NoraSubscriptionStore.IsUsableServer(first) &&
                NoraSubscriptionStore.IsSupportedXrayProtocol(original.Servers[0].Protocol) &&
                NoraSubscriptionStore.SingleKrotChoice(original.Servers) is null &&
                NoraSubscriptionStore.SingleKrotChoice([first]) == first, "mixed order and explicit profile selection");
            Require(NoraProtectedDisplay.IsProtected(first) && !NoraProtectedDisplay.TryDisclose(first, () => throw new Exception()) &&
                !NoraProtectedDisplay.EndpointText(first).Contains(first.Host), "protected display");
            Require(NoraSubscriptionStore.BuildXrayConfig(original.Servers[0]).Contains("vless") &&
                Blocked(() => NoraSubscriptionStore.BuildXrayConfig(first)) &&
                Blocked(() => NoraSubscriptionStore.BuildSingBoxConfig(first)), "separate backends");
            Require(!Directory.Exists(Path.Combine(root, "profiles")) && !string.Join(" ", log).Contains(key) &&
                Directory.GetFiles(NoraSubscriptionStore.Root, "*.json", SearchOption.AllDirectories)
                    .All(path => !File.ReadAllText(path).Contains(key) && !File.ReadAllText(path).Contains("test-credential")), "private at rest");
            Require(!NoraDiagnosticRedactor.Sanitize(key).Contains(key), "diagnostic key redaction");
            VerifyLifecycleAsync(first).GetAwaiter().GetResult();
            VerifyManagedStopAsync().GetAwaiter().GetResult();
            var oldRevision = first.Krot!.Revision;
            var oldConfig = NoraKrotSubscription.LoadCurrentProfile(first.LocalPath, oldRevision);
            Require(oldConfig.CredentialId == "test-credential" && oldConfig.CredentialKey.Length == 44, "standalone-compatible key");
            var next = Fetch(Key("🇳🇱 AUTO Netherlands", version: 2), xray);
            NoraSubscriptionStore.Store(next, url);
            var renewed = NoraSubscriptionStore.LoadAll().Single().Servers[0];
            Require(!NoraWpfWindow.IsSelectedConnection(first, renewed) && NoraWpfWindow.IsSelectedConnection(renewed, renewed),
                "a rotated key at the same path can be explicitly selected while the old session is active");
            Require(handler.Calls == 2 && renewed.Id == first.Id && renewed.LocalPath == NoraAppState.TryLoadActiveProfilePath() &&
                !NoraSubscriptionStore.IsAutomaticServer(renewed) && !NoraSubscriptionStore.IsUsableServer(first) &&
                !NoraSubscriptionStore.SameRuntimeConnection(first, renewed) && NoraSubscriptionStore.IsUsableServer(renewed) &&
                Blocked(() => NoraKrotSubscription.LoadCurrentProfile(first.LocalPath, oldRevision)), "active selection and key rotation");
            var (profile, policy) = renewed.Krot!.Open(renewed);
            Require(profile.CredentialKey != oldConfig.CredentialKey && profile.Servers[0].Address == renewed.Host, "updated credential");
            var router = NoraKrotSubscriptionCore.BuildRouter(profile.Tunnel, policy, "Ethernet");
            using var document = JsonDocument.Parse(router);
            var config = document.RootElement;
            var ingress = config.GetProperty("inbounds")[0];
            var vpn = config.GetProperty("outbounds")[0];
            var route = config.GetProperty("route");
            var rules = route.GetProperty("rules");
            var dns = config.GetProperty("dns");
            Require(ingress.GetProperty("strict_route").GetBoolean() &&
                ingress.GetProperty("route_address").GetArrayLength() == 4 &&
                rules[0].GetProperty("action").GetString() == "reject" && rules[0].GetProperty("ip_version").GetInt32() == 6 &&
                route.GetProperty("final").GetString() == "krot" && vpn.GetProperty("tag").GetString() == "krot" &&
                vpn.GetProperty("bind_interface").GetString() == profile.Tunnel.InterfaceName &&
                vpn.GetProperty("inet4_bind_address").GetString() == profile.Tunnel.ClientIp &&
                dns.GetProperty("final").GetString() == "tunnel" && dns.GetProperty("servers")[0].GetProperty("detour").GetString() == "krot" &&
                rules[4].GetProperty("action").GetString() == "reject" &&
                rules[4].GetProperty("domain_suffix")[0].GetString() == "blocked.ru" &&
                dns.GetProperty("rules")[0].GetProperty("action").GetString() == "reject" &&
                rules[5].GetProperty("domain_suffix").EnumerateArray().Select(e => e.GetString()).ToHashSet().SetEquals(["ru", "su", "xn--p1ai", "yandex.com"]) &&
                rules[6].GetProperty("ip_cidr")[0].GetString() == "203.0.113.0/24" &&
                !router.Contains("test-credential"), "split route, strict default and DNS");
            var path = Path.Combine(root, "router.json");
            File.WriteAllText(path, router);
            if (validateCoreSyntax)
                NoraDiscordRouting.CheckConfigAsync(path, TimeSpan.FromSeconds(10), CancellationToken.None, discordMode: false).GetAwaiter().GetResult();
            var full = NoraKrotSubscription.Parse(Key("Full fixture", fullTunnel: true));
            var (fullProfile, fullPolicy) = full.Krot!.Open(full);
            Require(fullPolicy.Direct.IsEmpty, "empty provider direct collections remain full tunnel");
            using var fullRouter = JsonDocument.Parse(NoraKrotSubscriptionCore.BuildRouter(fullProfile.Tunnel, fullPolicy, "Physical fixture"));
            Require(fullRouter.RootElement.GetProperty("route").GetProperty("rules").EnumerateArray().All(rule =>
                    !rule.TryGetProperty("outbound", out var outbound) || outbound.GetString() != "direct") &&
                fullRouter.RootElement.GetProperty("dns").GetProperty("rules").EnumerateArray().All(rule =>
                    !rule.TryGetProperty("server", out var resolver) || resolver.GetString() != "regional"), "full config has no empty direct catch-all or regional DNS scope");
            Require(NoraSubscriptionRoutingTests.Run(output, validateCoreSyntax) == 0, "routing/DNS configuration scenarios");

            foreach (var malformed in new[] { "nora1.invalid", Key("Bad", ip: "0.0.0.0/0"), Key("Bad", host: "invalid host") })
                Require(Blocked(() => Fetch(xray, malformed)), "invalid mixed generation");
            Require(Blocked(() => Fetch(key, Key("Conflict", 2))) &&
                NoraKrotSubscription.LoadCurrentProfile(renewed.LocalPath, renewed.Krot.Revision).CredentialKey == profile.CredentialKey, "last good generation");
            var oldXray = next.Servers.Single(row => row.Krot is null);
            NoraAppState.SaveActiveProfilePath(oldXray.LocalPath);
            var only = NoraSubscriptionStore.Store(Fetch(key), url);
            Require(only.Servers.Single().Krot is not null && only.RetainedServers.All(record => record.Krot is null) &&
                NoraSubscriptionStore.LoadAll().Single().Servers.Single().Protocol == "KRot" &&
                NoraSubscriptionStore.TryLoadServer(first.LocalPath, out var saved) && saved.Protocol == "KRot" &&
                !NoraSubscriptionStore.IsUsableServer(original.Servers[0]) &&
                NoraSubscriptionStore.TryLoadServer(oldXray.LocalPath, out var retained) && retained.IsRetained &&
                NoraSubscriptionStore.SingleKrotChoice(only.Servers)?.LocalPath == saved.LocalPath &&
                NoraSubscriptionStore.SingleKrotChoice([saved, saved]) is null, "mixed to KRot only");
            var removed = NoraSubscriptionStore.Store(Fetch(xray), url);
            Require(removed.Servers.Single().Krot is null && !NoraSubscriptionStore.IsUsableServer(only.Servers[0]) &&
                !NoraSubscriptionStore.TryLoadServer(first.LocalPath, out _) &&
                Blocked(() => NoraKrotSubscription.LoadCurrentProfile(first.LocalPath, oldRevision)), "revocation");
            output.WriteLine($"KROT SUBSCRIPTION PASS: one fetch, mixed order, DPAPI, protection, rotation, stale/removed keys, full/split DNS, IPv6 rejection, fake lifecycle/GUI-stop/EOF; core_syntax={(validateCoreSyntax ? "validated" : "skipped")}");
            return 0;
        }
        catch (Exception ex) { output.WriteLine("KROT SUBSCRIPTION FAIL: " + ex.Message); return 1; }
        finally
        {
            Environment.SetEnvironmentVariable("NORA_DATA_ROOT", priorRoot);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyManagedStopAsync()
    {
        var prior = Console.In;
        try
        {
            foreach (var command in new[] { "other\nstop\n", "" })
            {
                var stops = 0;
                Console.SetIn(new StringReader(command));
                await NvpConsole.CreateInteractiveStopTask(() => stops++, managed: true).WaitAsync(TimeSpan.FromSeconds(2));
                Require(stops == 1, "stop command or closed child pipe");
            }
        }
        finally { Console.SetIn(prior); }
    }

    private static async Task VerifyLifecycleAsync(NoraSubscriptionServer server)
    {
        var timeout = TimeSpan.FromSeconds(2);
        var relay = new FakeCore();
        var router = new FakeCore();
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new NoraKrotSubscriptionCore(server, relay, router, (_, ct) => probe.Task.WaitAsync(ct));
        var pending = session.StartAsync(timeout);
        Require(relay.Started && !router.Started, "probe gates router startup");
        await session.StopAsync(timeout).WaitAsync(timeout);
        try { await pending.WaitAsync(timeout); throw new InvalidOperationException("cancellation lost"); }
        catch (OperationCanceledException) { }
        Require(!router.Started && relay.Stops == 1, "cancel before interception");

        relay = new FakeCore();
        router = new FakeCore();
        session = new NoraKrotSubscriptionCore(server, relay, router, (_, _) => Task.CompletedTask);
        await session.StartAsync(timeout);
        relay.Exit();
        await session.WaitForExitAsync().WaitAsync(timeout);
        Require(session.HoldingRoutes && router.Started && router.Stops == 0, "unexpected relay loss preserves interception");
        await Task.WhenAll(session.StopAsync(timeout), session.StopAsync(timeout)).WaitAsync(timeout);
        Require(!session.HoldingRoutes && router.Stops == 1 && relay.Stops == 1, "single disconnect cleanup");

        relay = new FakeCore();
        router = new FakeCore();
        session = new NoraKrotSubscriptionCore(server, relay, router, (_, _) => Task.CompletedTask);
        await session.StartAsync(timeout);
        router.Exit();
        await relay.WaitForExitAsync().WaitAsync(timeout);
        Require(!session.HoldingRoutes && relay.Stops == 1, "router exit stops relay");
    }

    private sealed class FakeCore : IVpnCoreProcess
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Started;
        internal int Stops;
        public Task StartAsync(TimeSpan timeout) { Started = true; return Task.CompletedTask; }
        public Task StopAsync(TimeSpan timeout) { Stops++; Exit(); return Task.CompletedTask; }
        public Task WaitForExitAsync() => _exit.Task;
        internal void Exit() => _exit.TrySetResult();
    }

    private static bool Blocked(Action action)
    {
        try { action(); return false; }
        catch (NoraAppException) { return true; }
    }

    private static void Require(bool condition, string stage)
    {
        if (!condition) throw new InvalidOperationException(stage);
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        internal string Body = "";
        internal bool Negotiated = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Negotiated &= request.Headers.GetValues("X-Nora-Client").Single() == "nora-windows" &&
                request.Headers.GetValues("X-Nora-Capabilities").Single() == "display-v1, krot-v1" &&
                request.Headers.GetValues("X-HWID").Single() == "fixture";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(Body, Encoding.UTF8, "application/json")
            };
            response.Headers.TryAddWithoutValidation("hide-settings", "1");
            return Task.FromResult(response);
        }
    }
}
#endif
