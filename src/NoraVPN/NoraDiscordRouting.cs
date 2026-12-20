#if WINDOWS
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Nvp;

/// <summary>
/// Stores the user's Discord-only routing preference. This is a free routing
/// feature and is intentionally independent from appearance settings.
/// </summary>
internal static class NoraDiscordModeSettings
{
    private sealed class SettingsFile
    {
        public bool Enabled { get; set; }
    }

    public static bool Enabled
    {
        get
        {
            try
            {
                var path = SettingsPath();
                if (!File.Exists(path))
                    return false;
                return (JsonSerializer.Deserialize<SettingsFile>(File.ReadAllText(path)) ?? new SettingsFile()).Enabled;
            }
            catch
            {
                return false;
            }
        }
        set
        {
            try { SetEnabledOrThrow(value); }
            catch
            {
                // A preference write must never interfere with normal VPN use.
            }
        }
    }

    public static void SetEnabledOrThrow(bool enabled)
    {
        var path = SettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        var json = JsonSerializer.Serialize(new SettingsFile { Enabled = enabled }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(temporary, json);
        File.Move(temporary, path, overwrite: true);
    }

    public static string VoiceAssetPath => Path.Combine(AppContext.BaseDirectory, "assets", "router-with-screen-svgrepo-com.svg");

    public static IReadOnlyList<string> MissingComponents()
    {
        var required = new[]
        {
            NoraSubscriptionStore.SingBoxPath(),
            VoiceAssetPath
        };
        return required.Where(path => !File.Exists(path)).ToArray();
    }

    public static async Task PrepareAsync(Action<string> status, Action<string> log, CancellationToken cancellationToken)
    {
        status("Checking Discord routing components…");
        var missing = MissingComponents();
        if (missing.Count > 0)
            throw new NoraAppException(
                "NORA-DIS-9101",
                "Discord Mode components are missing: " + string.Join(", ", missing.Select(Path.GetFileName)) +
                ". Restore the complete NORA portable folder and try again.");

        cancellationToken.ThrowIfCancellationRequested();
        status("Validating the Discord-only route…");
        log("[discord] validating Discord-only routing configuration");
        var runtime = Path.Combine(NoraAppState.DataRoot, "runtime");
        Directory.CreateDirectory(runtime);
        var configPath = Path.Combine(runtime, "discord-mode-check.json");
        try
        {
            var config = await NoraDiscordRouting.BuildForSocksAsync(9, cancellationToken);
            File.WriteAllText(configPath, config);
            await NoraDiscordRouting.CheckConfigAsync(configPath, TimeSpan.FromSeconds(10), cancellationToken);
        }
        finally
        {
            try { File.Delete(configPath); } catch { }
        }

        status("Discord Mode is ready");
        log("[discord] Discord Mode components are ready");
    }

    private static string SettingsPath() => Path.Combine(NoraAppState.DataRoot, "discord-mode.json");
}

internal interface INoraDiscordModeCore
{
    Task VerifyDiscordPathAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

internal sealed record NoraDiscordModeTransitionResult(
    bool Success,
    bool Disconnected,
    bool Reconnected,
    bool RolledBack,
    bool PreviousModeRestored,
    Exception? Error);

/// <summary>
/// Coordinates a routing-mode switch as a transaction. The delegates keep the
/// policy independently testable without starting a VPN core, TUN or route.
/// </summary>
internal static class NoraDiscordModeTransition
{
    public static async Task<NoraDiscordModeTransitionResult> RunAsync(
        bool targetEnabled,
        bool previousEnabled,
        bool wasConnected,
        Func<Task<bool>> disconnect,
        Func<CancellationToken, Task> prepare,
        Action<bool> persistMode,
        Action restoreSelection,
        Func<Task<bool>> reconnect,
        Action<string> status,
        CancellationToken cancellationToken = default)
    {
        var disconnected = false;
        var modeChanged = false;
        try
        {
            if (wasConnected)
            {
                status("Disconnecting the current VPN connection…");
                if (!await disconnect().ConfigureAwait(true))
                {
                    restoreSelection();
                    return new NoraDiscordModeTransitionResult(false, false, false, false, true, null);
                }
                disconnected = true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (targetEnabled)
            {
                status("Preparing Discord Mode…");
                await prepare(cancellationToken).ConfigureAwait(true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            persistMode(targetEnabled);
            modeChanged = true;
            restoreSelection();

            var reconnected = false;
            if (wasConnected)
            {
                status(targetEnabled
                    ? "Reconnecting the previous server in Discord Mode…"
                    : "Reconnecting the previous server in normal VPN mode…");
                reconnected = await reconnect().ConfigureAwait(true);
                if (!reconnected)
                    throw new InvalidOperationException("The previous VPN server could not reconnect after the routing mode changed.");
            }

            return new NoraDiscordModeTransitionResult(true, disconnected, reconnected, false, false, null);
        }
        catch (Exception ex)
        {
            var failures = new List<Exception> { ex };
            var previousModeRestored = !modeChanged;
            if (modeChanged)
            {
                try
                {
                    persistMode(previousEnabled);
                    previousModeRestored = true;
                }
                catch (Exception rollbackModeError)
                {
                    failures.Add(rollbackModeError);
                }
            }
            var selectionRestored = false;
            try
            {
                restoreSelection();
                selectionRestored = true;
            }
            catch (Exception selectionError)
            {
                failures.Add(selectionError);
            }

            var rollbackReconnected = false;
            if (wasConnected && disconnected && previousModeRestored && selectionRestored)
            {
                status("Restoring the previous VPN connection…");
                try
                {
                    rollbackReconnected = await reconnect().ConfigureAwait(true);
                }
                catch (Exception reconnectError)
                {
                    failures.Add(reconnectError);
                }
            }
            var rolledBack = previousModeRestored && selectionRestored &&
                             (!wasConnected || !disconnected || rollbackReconnected);
            var error = failures.Count == 1 ? failures[0] : new AggregateException(failures);
            return new NoraDiscordModeTransitionResult(
                false,
                disconnected,
                rollbackReconnected,
                rolledBack,
                previousModeRestored,
                error);
        }
    }

    internal static bool RunSelfTest(out string detail)
    {
        static Func<Task<bool>> Step(List<string> trace, string step, bool result = true) => () =>
        {
            trace.Add(step);
            return Task.FromResult(result);
        };
        static Func<CancellationToken, Task> Prepare(List<string> trace, bool fail = false) => _ =>
        {
            trace.Add("P");
            return fail ? Task.FromException(new InvalidOperationException("fixture prepare failure")) : Task.CompletedTask;
        };

        var successTrace = new List<string>();
        var successMode = false;
        var success = RunAsync(
            true, false, true,
            Step(successTrace, "D"), Prepare(successTrace),
            value => { successMode = value; successTrace.Add("E"); },
            () => successTrace.Add("R"), Step(successTrace, "C"), _ => { }).GetAwaiter().GetResult();

        var readyTrace = new List<string>();
        var ready = RunAsync(
            true, false, false,
            Step(readyTrace, "D"), Prepare(readyTrace),
            _ => readyTrace.Add("E"), () => readyTrace.Add("R"),
            Step(readyTrace, "C"), _ => { }).GetAwaiter().GetResult();

        var prepareTrace = new List<string>();
        var prepareMode = false;
        var prepareFailure = RunAsync(
            true, false, true,
            Step(prepareTrace, "D"), Prepare(prepareTrace, fail: true),
            value => { prepareMode = value; prepareTrace.Add("E"); },
            () => prepareTrace.Add("R"), Step(prepareTrace, "C"), _ => { }).GetAwaiter().GetResult();

        var reconnectTrace = new List<string>();
        var reconnectMode = false;
        var reconnectCalls = 0;
        var reconnectFailure = RunAsync(
            true, false, true,
            Step(reconnectTrace, "D"), Prepare(reconnectTrace),
            value => { reconnectMode = value; reconnectTrace.Add("E"); },
            () => reconnectTrace.Add("R"),
            () =>
            {
                reconnectTrace.Add("C");
                reconnectCalls++;
                return Task.FromResult(reconnectCalls > 1);
            }, _ => { }).GetAwaiter().GetResult();

        var stopTrace = new List<string>();
        var stopFailure = RunAsync(
            true, false, true,
            Step(stopTrace, "D", result: false), Prepare(stopTrace),
            _ => stopTrace.Add("E"), () => stopTrace.Add("R"),
            Step(stopTrace, "C"), _ => { }).GetAwaiter().GetResult();

        var rollbackPersistTrace = new List<string>();
        var rollbackPersistCalls = 0;
        var rollbackReconnectCalls = 0;
        var rollbackPersistFailure = RunAsync(
            true, false, true,
            Step(rollbackPersistTrace, "D"), Prepare(rollbackPersistTrace),
            _ =>
            {
                rollbackPersistTrace.Add("E");
                rollbackPersistCalls++;
                if (rollbackPersistCalls > 1)
                    throw new IOException("fixture rollback persistence failure");
            },
            () => rollbackPersistTrace.Add("R"),
            () =>
            {
                rollbackPersistTrace.Add("C");
                rollbackReconnectCalls++;
                return Task.FromResult(false);
            }, _ => { }).GetAwaiter().GetResult();

        var passed = success.Success && successMode && success.Reconnected &&
                     successTrace.SequenceEqual(["D", "P", "E", "R", "C"], StringComparer.Ordinal) &&
                     ready.Success && readyTrace.SequenceEqual(["P", "E", "R"], StringComparer.Ordinal) &&
                     !prepareFailure.Success && prepareFailure.RolledBack && prepareFailure.Reconnected && !prepareMode &&
                     prepareTrace.SequenceEqual(["D", "P", "R", "C"], StringComparer.Ordinal) &&
                     !reconnectFailure.Success && reconnectFailure.RolledBack && reconnectFailure.Reconnected && !reconnectMode &&
                     reconnectTrace.SequenceEqual(["D", "P", "E", "R", "C", "E", "R", "C"], StringComparer.Ordinal) &&
                     !stopFailure.Success && !stopFailure.Disconnected &&
                     stopTrace.SequenceEqual(["D", "R"], StringComparer.Ordinal) &&
                     !rollbackPersistFailure.Success && !rollbackPersistFailure.RolledBack &&
                     !rollbackPersistFailure.PreviousModeRestored && rollbackReconnectCalls == 1 &&
                     rollbackPersistTrace.SequenceEqual(["D", "P", "E", "R", "C", "E", "R"], StringComparer.Ordinal);
        detail = passed
            ? "transition=disconnect/prepare/persist/restore/reconnect; rollback=verified"
            : "transition trace or rollback semantics are invalid";
        return passed;
    }
}

internal static class NoraDiscordRouting
{
    internal static readonly string[] ProcessNames =
    [
        "Discord.exe",
        "DiscordPTB.exe",
        "DiscordCanary.exe",
        "DiscordDevelopment.exe"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static async Task<string> BuildForSocksAsync(int socksPort, CancellationToken cancellationToken = default)
    {
        var physical = await FindPhysicalInterfaceNameAsync(cancellationToken).ConfigureAwait(false);
        return BuildForSocks(socksPort, physical, CreateSessionTunInterfaceName());
    }

    internal static string BuildForSocks(int socksPort, string physical, string tunInterfaceName)
    {
        var vpn = new JsonObject
        {
            ["type"] = "socks",
            ["tag"] = "vpn",
            ["server"] = "127.0.0.1",
            ["server_port"] = socksPort
        };
        return Build(vpn, physical, tunInterfaceName);
    }

    public static async Task<string> BuildForInterfaceAsync(
        string interfaceName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(interfaceName))
            throw new ArgumentException("The KRot interface name is required.", nameof(interfaceName));
        var physical = await FindPhysicalInterfaceNameAsync(cancellationToken).ConfigureAwait(false);
        return BuildForInterface(interfaceName, physical, CreateSessionTunInterfaceName());
    }

    internal static string BuildForInterface(string interfaceName, string physical, string tunInterfaceName)
    {
        var vpn = new JsonObject
        {
            ["type"] = "direct",
            ["tag"] = "vpn",
            ["bind_interface"] = interfaceName
        };
        return Build(vpn, physical, tunInterfaceName);
    }

    private static string Build(JsonObject vpnOutbound, string physical, string tunInterfaceName)
    {
        var processNames = new JsonArray();
        foreach (var name in ProcessNames)
            processNames.Add(name);

        var root = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "info", ["timestamp"] = true },
            ["inbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "tun",
                    ["tag"] = "discord-in",
                    ["interface_name"] = tunInterfaceName,
                    ["address"] = new JsonArray("172.21.0.1/30"),
                    ["mtu"] = 1400,
                    ["stack"] = "mixed",
                    ["auto_route"] = true,
                    ["strict_route"] = false,
                    ["route_address"] = new JsonArray("0.0.0.0/1", "128.0.0.0/1")
                }
            },
            ["outbounds"] = new JsonArray
            {
                vpnOutbound,
                new JsonObject
                {
                    ["type"] = "direct",
                    ["tag"] = "direct",
                    ["bind_interface"] = physical
                }
            },
            ["route"] = new JsonObject
            {
                ["rules"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["process_name"] = processNames,
                        ["action"] = "route",
                        ["outbound"] = "vpn"
                    }
                },
                ["find_process"] = true,
                ["final"] = "direct"
            }
        };
        return root.ToJsonString(JsonOptions);
    }

    private static string CreateSessionTunInterfaceName()
        => "NORA-Xray-D-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8];

    public static async Task CheckConfigAsync(string configPath, TimeSpan timeout, CancellationToken cancellationToken, bool discordMode = true)
    {
        var executable = NoraSubscriptionStore.SingBoxPath();
        if (!File.Exists(executable))
            throw new NoraAppException(discordMode ? "NORA-DIS-9101" : "NORA-CON-2005", "sing-box.exe is missing from the NORA portable folder.");

        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        psi.ArgumentList.Add("check");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(configPath);
        using var process = Process.Start(psi) ?? throw new NoraAppException(discordMode ? "NORA-DIS-9102" : "NORA-KRT-3005", "Routing validation could not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        var output = ((await stdout) + Environment.NewLine + (await stderr)).Trim();
        if (process.ExitCode != 0)
            throw new NoraAppException(discordMode ? "NORA-DIS-9102" : "NORA-KRT-3005", "Routing configuration was rejected: " + output);
    }

    public static int RunSelfTest(TextWriter output, bool validateCoreSyntax = false)
    {
        var runtime = Path.Combine(NoraSelfTestPaths.BaseDirectory, "nora-discord-routing-selftest-" + Guid.NewGuid().ToString("N"));
        var originalDataRoot = Environment.GetEnvironmentVariable("NORA_DATA_ROOT");
        Environment.SetEnvironmentVariable("NORA_DATA_ROOT", Path.Combine(runtime, "data"));
        Directory.CreateDirectory(runtime);
        var socksPath = Path.Combine(runtime, "discord-socks.json");
        var interfacePath = Path.Combine(runtime, "discord-interface.json");
        try
        {
            var socks = BuildForSocks(20808, "Physical fixture", CreateSessionTunInterfaceName());
            var secondSocks = BuildForSocks(20809, "Physical fixture", CreateSessionTunInterfaceName());
            var bound = BuildForInterface("NORA-KRot-Test", "Physical fixture", CreateSessionTunInterfaceName());
            File.WriteAllText(socksPath, socks);
            File.WriteAllText(interfacePath, bound);

            using var socksJson = JsonDocument.Parse(socks);
            using var secondSocksJson = JsonDocument.Parse(secondSocks);
            using var boundJson = JsonDocument.Parse(bound);
            NoraDiscordModeSettings.SetEnabledOrThrow(true);
            var persistedOn = NoraDiscordModeSettings.Enabled;
            NoraDiscordModeSettings.SetEnabledOrThrow(false);
            var persistedOff = !NoraDiscordModeSettings.Enabled;
            var transitionPassed = NoraDiscordModeTransition.RunSelfTest(out var transitionDetail);
            var socksRoot = socksJson.RootElement;
            var boundRoot = boundJson.RootElement;
            var rule = socksRoot.GetProperty("route").GetProperty("rules")[0];
            var tunInterfaceName = socksRoot.GetProperty("inbounds")[0].GetProperty("interface_name").GetString();
            var secondTunInterfaceName = secondSocksJson.RootElement.GetProperty("inbounds")[0].GetProperty("interface_name").GetString();
            var names = rule.GetProperty("process_name").EnumerateArray().Select(x => x.GetString()).ToArray();
            var passed = persistedOn && persistedOff && transitionPassed &&
                         ProcessNames.All(name => names.Contains(name, StringComparer.OrdinalIgnoreCase)) &&
                         rule.GetProperty("outbound").GetString() == "vpn" &&
                         socksRoot.GetProperty("route").GetProperty("final").GetString() == "direct" &&
                         socksRoot.GetProperty("outbounds")[0].GetProperty("type").GetString() == "socks" &&
                         boundRoot.GetProperty("outbounds")[0].GetProperty("bind_interface").GetString() == "NORA-KRot-Test" &&
                         tunInterfaceName is not null && tunInterfaceName.StartsWith("NORA-Xray-D-", StringComparison.Ordinal) &&
                         !string.Equals(tunInterfaceName, secondTunInterfaceName, StringComparison.Ordinal) &&
                         !socks.Contains("steam", StringComparison.OrdinalIgnoreCase) &&
                         !socks.Contains("amnezia", StringComparison.OrdinalIgnoreCase);
            if (!passed)
            {
                output.WriteLine("DISCORD ROUTING SELF-TEST FAIL: config semantics are invalid");
                return 1;
            }

            if (validateCoreSyntax)
            {
                CheckConfigAsync(socksPath, TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
                CheckConfigAsync(interfacePath, TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
            }
            output.WriteLine($"DISCORD ROUTING SELF-TEST PASS: Discord-only process rules; final=direct; synthetic interface/SOCKS config; core_syntax={(validateCoreSyntax ? "validated" : "skipped")}; " + transitionDetail);
            return 0;
        }
        catch (Exception ex)
        {
            output.WriteLine("DISCORD ROUTING SELF-TEST FAIL: " + ex.GetBaseException().Message);
            return 1;
        }
        finally
        {
            Environment.SetEnvironmentVariable("NORA_DATA_ROOT", originalDataRoot);
            try { File.Delete(socksPath); } catch { }
            try { File.Delete(interfacePath); } catch { }
            try { Directory.Delete(runtime, recursive: true); } catch { }
        }
    }

    internal static async Task<string> FindPhysicalInterfaceNameAsync(CancellationToken cancellationToken)
    {
        var snapshot = await NoraNetworkInterfaceCache.GetSnapshotAsync(
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var candidates = snapshot.Interfaces
            .Where(x => x.OperationalStatus == OperationalStatus.Up)
            .Where(x => x.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .Where(x => !IsTunnelLike(x.Name + " " + x.Description))
            .Select(x => new
            {
                Interface = x,
                HasIpv4Gateway = SafeProperties(x)?.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any)) == true
            })
            .OrderByDescending(x => x.HasIpv4Gateway)
            .ToList();
        var selected = candidates.FirstOrDefault(x => x.HasIpv4Gateway)?.Interface ?? candidates.FirstOrDefault()?.Interface;
        if (selected is null)
            throw new NoraAppException("NORA-NET-7005", "No active physical Ethernet or Wi-Fi adapter with a gateway was found.");
        return selected.Name;
    }

    private static IPInterfaceProperties? SafeProperties(NetworkInterface networkInterface)
    {
        try { return networkInterface.GetIPProperties(); }
        catch { return null; }
    }

    private static bool IsTunnelLike(string value)
        => value.Contains("tunnel", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("wintun", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("tap", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("amnezia", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("wireguard", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("virtual", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("radmin", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("hamachi", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("nora", StringComparison.OrdinalIgnoreCase);
}

internal sealed class NoraSelectiveTunProcess(Func<CancellationToken, Task<string>> buildConfig, Action<string> log,
    bool discordMode = true, CancellationToken cancellationToken = default) : IVpnCoreProcess
{
    private Process? _process;
    private string _configPath = "";
    private string RouterName => discordMode ? "discord-router" : "krot-router";
    private NoraAppException Failure(string reason) => new(discordMode ? "NORA-DIS-9103" : "NORA-KRT-3005", RouterName + " " + reason);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task StartAsync(TimeSpan timeout)
    {
        var executable = NoraSubscriptionStore.SingBoxPath();
        if (!File.Exists(executable))
            throw new NoraAppException(discordMode ? "NORA-DIS-9101" : "NORA-CON-2005", "sing-box.exe is missing from the NORA portable folder.");
        var runtime = Path.Combine(NoraAppState.DataRoot, "runtime");
        Directory.CreateDirectory(runtime);
        _configPath = Path.Combine(runtime, RouterName + "-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".json");
        File.WriteAllText(_configPath, await buildConfig(cancellationToken));
        await NoraDiscordRouting.CheckConfigAsync(_configPath, TimeSpan.FromSeconds(10), cancellationToken, discordMode);
        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(_configPath);
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => HandleLine(e.Data);
        _process.ErrorDataReceived += (_, e) => HandleLine(e.Data);
        _process.Exited += (_, _) =>
        {
            if (!_ready.Task.IsCompleted)
                _ready.TrySetException(Failure("stopped before it became ready."));
            _exited.TrySetResult();
        };
        if (!_process.Start())
            throw Failure("could not start.");
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var registration = timeoutCts.Token.Register(() =>
            _ready.TrySetException(Failure("did not become ready in time.")));
        await _ready.Task.WaitAsync(cancellationToken);
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        var process = _process;
        if (process is not null && !process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await Task.WhenAny(_exited.Task, Task.Delay(timeout));
        }
        _exited.TrySetResult();
        try { if (_configPath.Length > 0) File.Delete(_configPath); } catch { }
    }

    public Task WaitForExitAsync() => _exited.Task;

    private void HandleLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        log("[" + RouterName + "] " + line);
        if (line.Contains("panic", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("fatal", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("access is denied", StringComparison.OrdinalIgnoreCase))
            _ready.TrySetException(Failure(line));
        else if (line.Contains("started", StringComparison.OrdinalIgnoreCase))
            _ready.TrySetResult();
    }
}

internal sealed class NoraDiscordKrotCoreProcess : IVpnCoreProcess, INoraDiscordModeCore
{
    private readonly IVpnCoreProcess _krot;
    private readonly IVpnCoreProcess _router;
    private readonly Func<TimeSpan, CancellationToken, Task> _probe;
    private readonly Action<string> _log;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private bool _verified;
    private bool _stopped;

    public NoraDiscordKrotCoreProcess(string profilePath, Action<string> log)
    {
        var config = NvpConfig.Load(profilePath);
        _log = log;
        _krot = new NvpCoreProcess(profilePath, log, selectiveMode: true);
        _router = new NoraSelectiveTunProcess(
            cancellationToken => NoraDiscordRouting.BuildForInterfaceAsync(config.Tunnel.InterfaceName, cancellationToken),
            log, cancellationToken: _stopping.Token);
        _probe = async (timeout, ct) =>
        {
            var result = await NoraDiscordInterfaceProbe.ProbeAsync(config.Tunnel.InterfaceName, timeout, ct);
            if (!result.Success)
                throw new NoraAppException("NORA-DIS-9103", "KRot selective route is unavailable: " + result.Detail);
            _log($"[discord] KRot selective route ready on {result.InterfaceName}; probe_ms={result.Milliseconds}");
        };
    }

    internal NoraDiscordKrotCoreProcess(IVpnCoreProcess krot, IVpnCoreProcess router,
        Func<TimeSpan, CancellationToken, Task> probe, Action<string>? log = null)
    {
        _krot = krot;
        _router = router;
        _probe = probe;
        _log = log ?? (_ => { });
    }

    public async Task StartAsync(TimeSpan timeout)
    {
        var ct = _stopping.Token;
        await _lifecycle.WaitAsync(ct);
        Task? starting = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            _log("[discord] starting KRot as a selective VPN egress");
            starting = _krot.StartAsync(timeout);
            await starting.WaitAsync(ct);
            await VerifyDiscordPathAsync(TimeSpan.FromSeconds(10), ct);
            ct.ThrowIfCancellationRequested();
            _log("[discord] starting process-based Discord routing");
            starting = _router.StartAsync(timeout);
            await starting.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            _ = MonitorExitAsync();
        }
        catch
        {
            _stopping.Cancel();
            try { await StopChildrenAsync(TimeSpan.FromSeconds(4)); } catch { }
            // Stopping the owned child settles its readiness task. Do not let
            // a cancelled start outlive Disconnect and launch the next child.
            if (starting is not null)
                try { await starting; } catch { }
            throw;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task VerifyDiscordPathAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        linked.Token.ThrowIfCancellationRequested();
        if (_verified) return;
        await _probe(timeout, linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        _verified = true;
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        _stopping.Cancel();
        await _lifecycle.WaitAsync();
        try { await StopChildrenAsync(timeout); }
        finally { _lifecycle.Release(); }
    }

    public Task WaitForExitAsync() => _exited.Task;

    internal bool HoldingRoutes => !_stopping.IsCancellationRequested &&
        _krot.WaitForExitAsync().IsCompleted && !_router.WaitForExitAsync().IsCompleted;

    private async Task StopChildrenAsync(TimeSpan timeout)
    {
        if (_stopped) return;
        try { await _router.StopAsync(timeout); }
        finally
        {
            await _krot.StopAsync(timeout);
            _stopped = true;
            _exited.TrySetResult();
        }
    }

    private async Task MonitorExitAsync()
    {
        await Task.WhenAny(_router.WaitForExitAsync(), _krot.WaitForExitAsync());
        _exited.TrySetResult();
        if (HoldingRoutes) await _router.WaitForExitAsync();
        await StopAsync(TimeSpan.FromSeconds(5));
    }
}

internal sealed record NoraDiscordInterfaceProbeResult(
    bool Success,
    long Milliseconds,
    string InterfaceName,
    string Detail);

internal static class NoraDiscordInterfaceProbe
{
    private const int IpUnicastInterface = 31;

    public static async Task<NoraDiscordInterfaceProbeResult> ProbeAsync(
        string interfaceName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var snapshot = await NoraNetworkInterfaceCache.GetSnapshotAsync(
            forceRefresh: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var selected = snapshot.Interfaces
            .Select(networkInterface => new
            {
                Interface = networkInterface,
                V4 = SafeV4(networkInterface),
                Address = SafeAddresses(networkInterface).FirstOrDefault(address =>
                    address.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(address.Address))?.Address
            })
            .FirstOrDefault(item => item.V4 is not null && item.Address is not null &&
                item.Interface.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase));
        if (selected?.V4 is null || selected.Address is null)
            return new(false, 0, interfaceName, "The KRot interface does not have an IPv4 address.");

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.SetSocketOption(
                SocketOptionLevel.IP,
                (SocketOptionName)IpUnicastInterface,
                IPAddress.HostToNetworkOrder(selected.V4.Index));
            socket.Bind(new IPEndPoint(selected.Address, 0));
        }
        catch (Exception ex)
        {
            return new(false, 0, interfaceName, "Windows could not bind a probe to the KRot interface: " + ex.Message);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443), timeoutCts.Token);
            return new(true, Math.Max(1, stopwatch.ElapsedMilliseconds), interfaceName, "TCP passed through the KRot interface.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, Math.Max(1, stopwatch.ElapsedMilliseconds), interfaceName, "The KRot interface probe timed out.");
        }
        catch (Exception ex)
        {
            return new(false, Math.Max(1, stopwatch.ElapsedMilliseconds), interfaceName, ex.GetBaseException().Message);
        }
    }

    private static IPv4InterfaceProperties? SafeV4(NetworkInterface networkInterface)
    {
        try { return networkInterface.GetIPProperties().GetIPv4Properties(); }
        catch { return null; }
    }

    private static IReadOnlyList<UnicastIPAddressInformation> SafeAddresses(NetworkInterface networkInterface)
    {
        try { return networkInterface.GetIPProperties().UnicastAddresses.ToArray(); }
        catch { return []; }
    }
}
#endif
