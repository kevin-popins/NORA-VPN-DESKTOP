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
            output.WriteLine("CLIENT RECOVERY PASS: two long offline cycles; expired/no ticket -> authenticated fresh channel; same fake TUN/routes; bounded first TLS; no auth retry; Stop/backoff/stalled/late attach cancelled; no runtime networking");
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
            await Cancelled(pending);
            releaseTls.TrySetResult(new FakeChannel(6));
            await Cancelled(unfinished!);
            Require(state.Attachments == attachments && ReferenceEquals(state.Tun, originalTun) && tunCreations == 1 && routeApplications == 1,
                "stalled TLS cannot attach or reconfigure after Stop");
        }
    }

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
