using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace Nvp;

// Only injected channel/TUN/route stand-ins are used. No sockets, TLS session,
// credential calculation, operating-system networking or process is created.
internal static class NvpClientRecoverySelfTests
{
    internal static int Run(TextWriter output)
    {
        try
        {
            RunAsync().GetAwaiter().GetResult();
            output.WriteLine("CLIENT RECOVERY PASS: long offline cycles; bounded packet replay; single drained opener; terminal peer-stop; atomic stopped-channel gate; bounded first TLS; standalone lifecycle/fail-closed routing; no runtime networking");
            return 0;
        }
        catch (Exception exception) { output.WriteLine("CLIENT RECOVERY FAIL: " + exception.GetType().Name + ": " + exception.Message); return 1; }
    }

    private static async Task RunAsync()
    {
        var tunCreations = 0;
        var routeApplications = 0;
        var state = new FakeSession(() => { tunCreations++; return new object(); }, () => routeApplications++);
        var originalTun = state.Tun;
        for (var cycle = 1; cycle <= 2; cycle++)
        {
            var offline = TimeSpan.Zero;
            var calls = 0;
            var result = await NvpClientRecovery.RecoverAsync(token =>
            {
                calls++;
                Require(token.CanBeCanceled, "deadline exists before the TCP/TLS delegate");
                if (offline < TimeSpan.FromMinutes(4))
                    return Task.FromException(new SocketException((int)SocketError.NetworkDown));
                var resumed = NvpClientRecovery.AttachAuthenticatedChannel(new FakeChannel(cycle), "fresh-" + cycle,
                    resumed: false, token, state.Attach);
                Require(!resumed, "fresh authenticated session is accepted without resume acceptance");
                return Task.CompletedTask;
            }, _ => { }, CancellationToken.None, delay: (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                offline += TimeSpan.FromMinutes(2);
                return Task.CompletedTask;
            });
            Require(result && calls == 3 && offline > TimeSpan.FromSeconds(90) && state.Ticket == "fresh-" + cycle &&
                state.Channel?.Id == cycle && ReferenceEquals(state.Tun, originalTun) && tunCreations == 1 && routeApplications == 1,
                "outage beyond both old windows preserves TUN/routes and rotates the ticket");
        }

        state.Ticket = "expired";
        NvpClientRecovery.AttachAuthenticatedChannel(new FakeChannel(3), "", resumed: false, CancellationToken.None, state.Attach);
        Require(state.Ticket is null, "fresh success clears an absent replacement ticket");
        var noTicketCalls = 0;
        Require(await NvpClientRecovery.RecoverAsync(token =>
        {
            noTicketCalls++;
            Require(state.Ticket is null, "older-server connection has no resume ticket");
            NvpClientRecovery.AttachAuthenticatedChannel(new FakeChannel(4), null, false, token, state.Attach);
            return Task.CompletedTask;
        }, _ => { }, CancellationToken.None) && noTicketCalls == 1 && state.Ticket is null, "older server fresh-auth backcompat");

        foreach (var rejection in new Exception[]
        {
            new AuthenticationException("fixture certificate rejection"), new UnauthorizedAccessException("fixture credential rejection"),
            new InvalidDataException("fixture handshake refusal"), new InvalidOperationException("fixture authenticated protocol rejection"),
            new CryptographicException("fixture authentication failure"), new IOException("wrapped", new AuthenticationException("fixture"))
        })
        {
            var calls = 0;
            var delays = 0;
            var result = await NvpClientRecovery.RecoverAsync(_ => { calls++; return Task.FromException(rejection); }, _ => { }, CancellationToken.None,
                delay: (_, _) => { delays++; return Task.CompletedTask; });
            Require(!result && calls == 1 && delays == 0, "certificate/authentication/protocol rejection never retries");
        }

        var boundedTlsCalls = 0;
        await Cancelled(NvpClientRecovery.OpenBoundedAsync(async token =>
        {
            boundedTlsCalls++;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new FakeChannel(5);
        }, CancellationToken.None, TimeSpan.FromMilliseconds(30)));
        Require(boundedTlsCalls == 1, "first connection TLS stall is bounded");

        using (var stop = new CancellationTokenSource())
        {
            var enteredBackoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var pending = NvpClientRecovery.RecoverAsync(_ => { calls++; return Task.FromException(new IOException("fixture offline")); }, _ => { }, stop.Token,
                delay: async (_, token) => { enteredBackoff.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); });
            await enteredBackoff.Task.WaitAsync(TimeSpan.FromSeconds(2));
            stop.Cancel();
            await Cancelled(pending);
            Require(calls == 1, "Stop cancels backoff before another connection attempt");
        }

        using (var stop = new CancellationTokenSource())
        {
            var enteredTls = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTls = new TaskCompletionSource<FakeChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<FakeChannel>? unfinished = null;
            var attachments = state.Attachments;
            var pending = NvpClientRecovery.OpenBoundedAsync(token =>
            {
                unfinished = CompleteLateAsync(token);
                return unfinished;
            }, stop.Token, TimeSpan.FromSeconds(10));
            async Task<FakeChannel> CompleteLateAsync(CancellationToken token)
            {
                enteredTls.TrySetResult();
                var channel = await releaseTls.Task;
                NvpClientRecovery.AttachAuthenticatedChannel(channel, "must-not-attach", false, token, state.Attach);
                return channel;
            }
            await enteredTls.Task.WaitAsync(TimeSpan.FromSeconds(2));
            stop.Cancel();
            Require(!pending.IsCompleted, "cancelled opener remains owned until its work settles");
            releaseTls.TrySetResult(new FakeChannel(6));
            await Cancelled(pending);
            await Cancelled(unfinished!);
            Require(state.Attachments == attachments && ReferenceEquals(state.Tun, originalTun) && tunCreations == 1 && routeApplications == 1,
                "stalled TLS cannot attach or reconfigure after Stop");
        }

        await VerifyPacketReplayAsync();
        await VerifyDrainedOpenersAsync();
        await VerifyTerminalPeerStopAsync();
#if WINDOWS
        await VerifyStandaloneLifecycleAsync();
        VerifyWindowsServerCommands();
#endif
    }

    private static async Task VerifyPacketReplayAsync()
    {
        var channel = 1;
        var sends = 0;
        var recoveries = 0;
        var delivered = await NvpClientRecovery.SendWithRecoveryAsync<int>(_ => ValueTask.FromResult(channel),
            (_, _) => { sends++; throw new IOException("fixture channel lost"); },
            (_, _, _) => { recoveries++; channel++; return Task.FromResult(true); }, CancellationToken.None);
        Require(!delivered && sends == 2 && recoveries == 2 && channel == 3,
            "second write loss recovers for future traffic without a third replay or session stop");
        delivered = await NvpClientRecovery.SendWithRecoveryAsync<int>(_ => ValueTask.FromResult(channel),
            (_, _) => { sends++; return Task.CompletedTask; }, (_, _, _) => throw new InvalidOperationException("unexpected recovery"), CancellationToken.None);
        Require(delivered && sends == 3 && recoveries == 2, "subsequent packet uses the recovered channel");
        Require(!NvpClientRecovery.IsTerminalFailure(new ObjectDisposedException("old-channel")),
            "peer disposal of the old transport is transient");
        using var stop = new CancellationTokenSource();
        var stoppedSends = 0;
        await Cancelled(NvpClientRecovery.SendWithRecoveryAsync<int>(_ => ValueTask.FromResult(1),
            (_, _) => { stoppedSends++; throw new IOException("fixture offline"); },
            (_, _, _) => { stop.Cancel(); return Task.FromResult(true); }, stop.Token));
        Require(stoppedSends == 1, "Stop during recovery prevents replay of the pending packet");
    }

    private static async Task VerifyDrainedOpenersAsync()
    {
        var running = 0;
        var maximumRunning = 0;
        var calls = 0;
        var result = await NvpClientRecovery.RecoverAsync(async token =>
        {
            calls++;
            maximumRunning = Math.Max(maximumRunning, Interlocked.Increment(ref running));
            try
            {
                if (calls == 1)
                {
                    // Simulate an abortable TLS operation that reports a local
                    // cancellation as AuthenticationException after unwinding.
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    catch (OperationCanceledException)
                    {
                        await Task.Delay(20);
                        throw new AuthenticationException("fixture local socket abort");
                    }
                }
            }
            finally { Interlocked.Decrement(ref running); }
        }, _ => { }, CancellationToken.None, attemptTimeout: TimeSpan.FromMilliseconds(20), delay: (_, _) => Task.CompletedTask);
        Require(result && calls == 2 && maximumRunning == 1 && running == 0,
            "timeout drains one opener before retry and local TLS abort is not a certificate refusal");

        var aborted = 0;
        var released = new TaskCompletionSource<FakeChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Cancelled(NvpClientRecovery.OpenBoundedAsync(_ => released.Task, CancellationToken.None, TimeSpan.FromMilliseconds(20),
            abort: () => { Interlocked.Increment(ref aborted); released.TrySetResult(new FakeChannel(7)); }));
        Require(aborted == 1, "first TLS deadline aborts its owned transport and rejects late success");

        var lifetime = new NvpClientRecovery.ChannelLifetime();
        var effects = 0;
        lifetime.Stop();
        await Cancelled(Task.Run(() => NvpClientRecovery.AttachAuthenticatedChannel(new FakeChannel(8), null, false,
            CancellationToken.None, (_, _) => effects++, lifetime)));
        Require(effects == 0, "Stop blocks attachment even when the caller token has not yet been cancelled");
    }

    private static async Task VerifyTerminalPeerStopAsync()
    {
        using var stop = new CancellationTokenSource();
        var attempts = 0;
        var recovered = await NvpClientRecovery.RecoverAsync(_ =>
        {
            attempts++;
            throw new AuthenticationException("fixture rejected channel");
        }, _ => { }, stop.Token);
        Require(!recovered && attempts == 1, "terminal owner refuses recovery");
        stop.Cancel();
        await Cancelled(NvpClientRecovery.RecoverAsync(_ =>
        {
            attempts++;
            return Task.CompletedTask;
        }, _ => { }, stop.Token));
        Require(attempts == 1, "stopped peer direction cannot start another authentication attempt");
    }

#if WINDOWS
    private static async Task VerifyStandaloneLifecycleAsync()
    {
        var timeout = TimeSpan.FromSeconds(2);
        var relay = new FakeCore();
        var router = new FakeCore();
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new NoraDiscordKrotCoreProcess(relay, router, async (_, token) =>
        {
            probeEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var starting = session.StartAsync(timeout);
        await probeEntered.Task.WaitAsync(timeout);
        await session.StopAsync(timeout).WaitAsync(timeout);
        await Cancelled(starting);
        Require(!router.Started && relay.Stops == 1 && router.Stops == 1,
            "Stop during standalone probe prevents a late router start and cleans each child once");

        relay = new FakeCore(stallStart: true);
        router = new FakeCore();
        session = new NoraDiscordKrotCoreProcess(relay, router, (_, _) => Task.CompletedTask);
        starting = session.StartAsync(timeout);
        await relay.StartEntered.Task.WaitAsync(timeout);
        await session.StopAsync(timeout).WaitAsync(timeout);
        await Cancelled(starting);
        Require(!router.Started && relay.Stops == 1, "cancelled relay readiness is drained before Disconnect completes");

        relay = new FakeCore(); router = new FakeCore(stallStart: true);
        session = new NoraDiscordKrotCoreProcess(relay, router, (_, _) => Task.CompletedTask);
        starting = session.StartAsync(timeout);
        await router.StartEntered.Task.WaitAsync(timeout);
        await session.StopAsync(timeout).WaitAsync(timeout);
        await Cancelled(starting);
        Require(relay.Stops == 1 && router.Stops == 1 && !session.HoldingRoutes,
            "Stop during router readiness drains startup and cleans the pair once");

        relay = new FakeCore(); router = new FakeCore();
        session = new NoraDiscordKrotCoreProcess(relay, router, (_, _) => Task.CompletedTask);
        await session.StartAsync(timeout);
        relay.Exit();
        await session.WaitForExitAsync().WaitAsync(timeout);
        Require(session.HoldingRoutes && router.Stops == 0, "relay loss retains standalone interception");
        await Task.WhenAll(session.StopAsync(timeout), session.StopAsync(timeout)).WaitAsync(timeout);
        Require(!session.HoldingRoutes && relay.Stops == 1 && router.Stops == 1, "manual disconnect has one paired cleanup");

        relay = new FakeCore(); router = new FakeCore();
        session = new NoraDiscordKrotCoreProcess(relay, router, (_, _) => Task.CompletedTask);
        await session.StartAsync(timeout);
        router.Exit();
        await relay.WaitForExitAsync().WaitAsync(timeout);
        Require(relay.Stops == 1 && !session.HoldingRoutes, "router loss stops its owned relay");
    }

    private static void VerifyWindowsServerCommands()
    {
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            Console.SetError(error);
            foreach (var arguments in new string[][]
            {
                ["server", "must-not-be-opened:*.json"], ["users-sync", "must-not-be-opened:*.json"],
                ["user-add", "must-not-be-opened:*.json", "must-not-be-read:*.json"],
                ["user-disable", "must-not-be-opened:*.json", "fixture-user"], ["krot-management-selftest"],
                ["SERVER", "must-not-be-opened:*.json"]
            })
                Require(Program.Main(arguments) == 2,
                    "Windows rejects server management before parsing any path");
            Require(!Program.IsWindowsServerCommand("client") && !Program.IsWindowsServerCommand("client-selective"),
                "existing Windows client commands remain enabled");
            Require(typeof(Program).Assembly.GetType("Nvp.NvpServer") is null &&
                    typeof(Program).Assembly.GetType("Nvp.NvpProfileStore") is null,
                "server runner and credential mutation store are absent from Windows assembly");
            const string legacy = """{"credential_id":"fixture","credential_key":"AA==","panel_quotas":{"fixture":{"quota_epoch":1}}}""";
            var profile = System.Text.Json.JsonSerializer.Deserialize<NvpConfig>(legacy, NvpConfig.JsonOptions())!;
            using var serialized = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(profile, NvpConfig.JsonOptions()));
            Require(profile.CredentialId == "fixture" && profile.CredentialKey == "AA==" &&
                    serialized.RootElement.GetProperty("panel_quotas").GetProperty("fixture").GetProperty("quota_epoch").GetInt32() == 1,
                "existing client keys and unknown server-only JSON fields survive a round trip");
        }
        finally { Console.SetError(originalError); }
    }

    private sealed class FakeCore(bool stallStart = false) : IVpnCoreProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource StartEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Started;
        internal int Stops;
        public Task StartAsync(TimeSpan timeout)
        {
            Started = true; StartEntered.TrySetResult();
            return stallStart ? _ready.Task : Task.CompletedTask;
        }
        public Task StopAsync(TimeSpan timeout)
        {
            Stops++; _ready.TrySetCanceled(); Exit(); return Task.CompletedTask;
        }
        public Task WaitForExitAsync() => _exited.Task;
        internal void Exit() => _exited.TrySetResult();
    }
#endif

    private static async Task Cancelled(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("expected cancellation");
    }
    private static void Require(bool condition, string stage)
    {
        if (!condition) throw new InvalidOperationException(stage);
    }
    private sealed record FakeChannel(int Id);
    private sealed class FakeSession
    {
        internal readonly object Tun;
        internal string? Ticket = "expired";
        internal FakeChannel? Channel;
        internal int Attachments;
        internal FakeSession(Func<object> createTun, Action applyRoutes) { Tun = createTun(); applyRoutes(); }
        internal void Attach(FakeChannel channel, string? ticket) { Channel = channel; Ticket = ticket; Attachments++; }
    }
}
