#if WINDOWS
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nvp;

internal sealed class NoraKrotSubscriptionCore : IVpnCoreProcess, INoraDiscordModeCore
{
    private readonly IVpnCoreProcess _relay;
    private readonly IVpnCoreProcess _router;
    private readonly NoraSubscriptionServer _server;
    private readonly Func<TimeSpan, CancellationToken, Task> _probe;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private bool _verified;
    private bool _stopped;
    private readonly bool _discord;

    internal NoraKrotSubscriptionCore(NoraSubscriptionServer server, Action<string> writeLog, bool discord = false)
    {
        NoraProtectedDisplay.RequireConnectable(server);
        var key = server.Krot ?? throw new NoraAppException("NORA-KRT-3001", "Missing KRot subscription.");
        var (config, policy) = key.Open(server);
        _server = server;
        _discord = discord;
        var adapter = config.Tunnel.InterfaceName;
        _probe = async (timeout, ct) =>
        {
            var result = await NoraDiscordInterfaceProbe.ProbeAsync(adapter, timeout, ct);
            if (!result.Success) throw new NoraAppException("NORA-KRT-3006", "KRot interface failed verification.");
        };
        void Log(string message) => writeLog(NoraProtectedDisplay.SanitizeTargetLog(server, message));
        // Hand the child only the path and expected digest. It reloads the
        // committed manifest, so even a concurrent refresh cannot mix keys.
        _relay = new NvpCoreProcess(server.LocalPath, Log, selectiveMode: true, subscriptionRevision: key.Revision);
        _router = new NoraSelectiveTunProcess(async ct => discord
            ? await NoraDiscordRouting.BuildForInterfaceAsync(adapter, ct)
            : BuildRouter(config.Tunnel, policy, await NoraDiscordRouting.FindPhysicalInterfaceNameAsync(ct)),
            Log, discord, _stopping.Token);
    }

    internal NoraKrotSubscriptionCore(NoraSubscriptionServer server, IVpnCoreProcess relay, IVpnCoreProcess router,
        Func<TimeSpan, CancellationToken, Task> probe)
    {
        _server = server;
        _relay = relay;
        _router = router;
        _probe = probe;
    }

    internal static string BuildRouter(NvpTunnelConfig tunnel, NoraRoutePolicy policy, string physical)
    {
        // The physical route is opt-in. The default socket is pinned to both
        // Wintun and its source IP, even during a resume attempt or relay loss.
        var directDomains = JsonSerializer.SerializeToNode(policy.Direct.DomainSuffixes);
        var rules = new JsonArray
        {
            new JsonObject { ["ip_version"] = 6, ["action"] = "reject" },
            new JsonObject { ["action"] = "sniff" },
            new JsonObject { ["port"] = 53, ["action"] = "hijack-dns" },
            new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" }
        };
        var dnsRules = new JsonArray();
        if (policy.Block.DomainSuffixes.Count > 0)
        {
            // Reject before broader direct suffixes (including .ru) and before
            // either resolver is queried. Do not retain a DNS answer for them.
            var blocked = new JsonObject
            {
                ["domain_suffix"] = JsonSerializer.SerializeToNode(policy.Block.DomainSuffixes),
                ["action"] = "reject"
            };
            rules.Insert(4, blocked);
            dnsRules.Insert(0, blocked.DeepClone());
        }
        if (policy.Direct.DomainSuffixes.Count > 0)
        {
            rules.Add(new JsonObject { ["domain_suffix"] = directDomains, ["action"] = "route", ["outbound"] = "direct" });
            dnsRules.Add(new JsonObject { ["domain_suffix"] = directDomains!.DeepClone(), ["server"] = "regional" });
        }
        if (policy.Direct.IpCidrs.Count > 0)
            rules.Add(new JsonObject
            {
                ["ip_cidr"] = JsonSerializer.SerializeToNode(policy.Direct.IpCidrs),
                ["action"] = "route",
                ["outbound"] = "direct"
            });
        return JsonSerializer.Serialize(new
        {
            log = new { level = "info", timestamp = true },
            dns = new
            {
                servers = new object[]
                {
                    new { type = "udp", tag = "tunnel", server = tunnel.Dns[0], detour = "krot" },
                    new { type = "local", tag = "regional" }
                },
                rules = dnsRules,
                reverse_mapping = true,
                strategy = "ipv4_only",
                final = "tunnel"
            },
            inbounds = new[]
            {
                new
                {
                    type = "tun", tag = "krot-in", interface_name = "NORA-KR-" + Guid.NewGuid().ToString("N")[..8],
                    address = new[] { "172.20.0.1/30", "fd66:6b72::1/126" },
                    mtu = 1400, stack = "mixed", auto_route = true, strict_route = true,
                    route_address = new[] { "0.0.0.0/1", "128.0.0.0/1", "::/1", "8000::/1" }
                }
            },
            outbounds = new object[]
            {
                new { type = "direct", tag = "krot", bind_interface = tunnel.InterfaceName, inet4_bind_address = tunnel.ClientIp },
                new { type = "direct", tag = "direct", bind_interface = physical }
            },
            route = new { rules, default_domain_resolver = "tunnel", final = "krot" }
        });
    }

    public async Task StartAsync(TimeSpan timeout)
    {
        var ct = _stopping.Token;
        await _lifecycle.WaitAsync(ct);
        try
        {
            NoraProtectedDisplay.RequireConnectable(_server);
            await _relay.StartAsync(timeout).WaitAsync(ct);
            await VerifyDiscordPathAsync(TimeSpan.FromSeconds(10), ct);
            ct.ThrowIfCancellationRequested();
            await _router.StartAsync(timeout);
            _ = ObserveExitAsync();
        }
        finally { _lifecycle.Release(); }
    }

    public async Task VerifyDiscordPathAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_verified) return;
        await _probe(timeout, cancellationToken);
        _verified = true;
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        _stopping.Cancel();
        await _lifecycle.WaitAsync();
        try
        {
            if (_stopped) return;
            try { await _router.StopAsync(timeout); }
            finally
            {
                await _relay.StopAsync(timeout);
                _stopped = true;
                _exited.TrySetResult();
            }
        }
        finally { _lifecycle.Release(); }
    }

    public Task WaitForExitAsync() => _exited.Task;

    internal bool HoldingRoutes => !_discord && !_stopping.IsCancellationRequested &&
        _relay.WaitForExitAsync().IsCompleted && !_router.WaitForExitAsync().IsCompleted;

    private async Task ObserveExitAsync()
    {
        await Task.WhenAny(_router.WaitForExitAsync(), _relay.WaitForExitAsync());
        // Keep interception active after an unexpected relay failure until
        // the owner requests disconnect. Once routing itself exits, clean up.
        _exited.TrySetResult();
        if (HoldingRoutes)
            await _router.WaitForExitAsync();
        await StopAsync(TimeSpan.FromSeconds(5));
    }
}
#endif
