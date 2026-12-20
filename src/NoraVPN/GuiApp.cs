using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Nvp;

internal static class GuiApp
{
    public static void Run()
    {
        NoraWpfShell.Run();
    }
}

internal sealed class NvpCoreProcess(string profilePath, Action<string> log, bool selectiveMode = false, string? subscriptionRevision = null) : IVpnCoreProcess
{
    private Process? _process;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task StartAsync(TimeSpan timeout)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate nvp.exe");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        // Only GUI-managed children treat a closed input pipe as disconnect.
        psi.Environment["NORA_MANAGED_STDIN"] = "1";
        psi.ArgumentList.Add(selectiveMode ? "client-selective" : "client");
        psi.ArgumentList.Add(profilePath);
        if (subscriptionRevision is not null)
            psi.ArgumentList.Add(subscriptionRevision);

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => HandleLine(e.Data);
        _process.ErrorDataReceived += (_, e) => HandleLine(e.Data);
        _process.Exited += (_, _) =>
        {
            if (!_ready.Task.IsCompleted)
                _ready.TrySetException(new InvalidOperationException("KRot core exited before tunnel became ready"));
            _exited.TrySetResult();
        };

        if (!_process.Start())
            throw new InvalidOperationException("Cannot start KRot core process");
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        using var cts = new CancellationTokenSource(timeout);
        using var _ = cts.Token.Register(() => _ready.TrySetException(new TimeoutException("KRot core did not become ready in time")));
        await _ready.Task;
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        var p = _process;
        if (p is null)
            return;
        if (p.HasExited)
        {
            await p.WaitForExitAsync().WaitAsync(timeout);
            return;
        }
        try
        {
            await p.StandardInput.WriteLineAsync("stop");
            await p.StandardInput.FlushAsync();
        }
        catch
        {
        }

        var grace = timeout > TimeSpan.FromSeconds(2) ? timeout - TimeSpan.FromSeconds(1) : timeout / 2;
        var finished = await Task.WhenAny(_exited.Task, Task.Delay(grace));
        if (finished != _exited.Task && !p.HasExited)
        {
            try { p.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (p.HasExited) { }
        }
        // Drain redirected output, including the final traffic counters, before
        // the window commits the completed session and allows a new connection.
        await p.WaitForExitAsync().WaitAsync(timeout - grace);
    }

    public Task WaitForExitAsync() => _exited.Task;

    private void HandleLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        log(line);
        if (line.Contains("tunnel is up", StringComparison.OrdinalIgnoreCase))
            _ready.TrySetResult();
        if (line.Contains("[fatal]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Connect failed", StringComparison.OrdinalIgnoreCase))
            _ready.TrySetException(new InvalidOperationException(line));
    }
}

internal static class NoraAppState
{
    private sealed class StateFile
    {
        public string ActiveProfilePath { get; set; } = "";
    }

    public static string DataRoot
    {
        get
        {
            var overrideRoot = Environment.GetEnvironmentVariable("NORA_DATA_ROOT");
            var root = !string.IsNullOrWhiteSpace(overrideRoot)
                ? overrideRoot
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NORA VPN");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string TryLoadActiveProfilePath()
    {
        try
        {
            var path = StatePath();
            if (!File.Exists(path))
                return "";
            var state = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(path)) ?? new StateFile();
            return state.ActiveProfilePath;
        }
        catch
        {
            return "";
        }
    }

    public static void SaveActiveProfilePath(string profilePath)
    {
        try
        {
            var state = new StateFile { ActiveProfilePath = profilePath };
            File.WriteAllText(StatePath(), JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }

    private static string StatePath() => Path.Combine(DataRoot, "state.json");
}

internal sealed class NoraImportResult
{
    public string Protocol { get; init; } = "";
    public string ClientProfilePath { get; init; } = "";
    public string Message { get; init; } = "";
}

internal static class NoraProfileImporter
{
    public static async Task<NoraImportResult> ImportAsync(string text, Action<string> log)
    {
        text = NoraImportInput.Classify(text).Text;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("Paste a connection key first.");
        if (text.StartsWith("nora1.", StringComparison.OrdinalIgnoreCase))
            return ImportKRot(text, log);
        if (text.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
            return await StoreExternalProfileAsync("Xray Reality", text, ".uri");
        if (text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("awg://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("wireguard://", StringComparison.OrdinalIgnoreCase))
            return await StoreExternalProfileAsync("AWG 2.0", NormalizeAwgConfig(text), ".conf");
        throw new InvalidOperationException("Unsupported key. Expected nora1, VLESS Reality, or AWG/WireGuard config.");
    }

    internal static NvpConfig ParseKrotProfile(JsonElement root)
    {
        if (!string.Equals(root.GetProperty("schema").GetString(), "nora-connection-key-v1", StringComparison.Ordinal))
            throw new InvalidOperationException("Unsupported NORA key schema.");

        var server = root.GetProperty("server");
        var credentials = root.GetProperty("credentials");
        var profileId = root.TryGetProperty("profile_id", out var profileIdEl) ? profileIdEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(profileId))
            profileId = "krot-import-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");

        var host = server.GetProperty("host").GetString() ?? throw new InvalidOperationException("KRot key has no server.host.");
        var port = server.TryGetProperty("port", out var portEl) ? portEl.GetInt32() : 443;
        var tlsName = server.TryGetProperty("tls_name", out var tlsEl) ? tlsEl.GetString() ?? "" : "";
        var coverHost = server.TryGetProperty("cover_host", out var coverEl) ? coverEl.GetString() ?? "" : tlsName;
        var credentialId = credentials.GetProperty("credential_id").GetString() ?? "";
        var credentialKey = credentials.GetProperty("credential_key").GetString() ?? "";

        var tunnel = root.TryGetProperty("tunnel", out var tunnelEl) ? tunnelEl : default;
        var clientIp = tunnel.ValueKind == JsonValueKind.Object && tunnel.TryGetProperty("client_ip", out var cip) ? cip.GetString() ?? "10.66.0.2" : "10.66.0.2";
        var serverIp = tunnel.ValueKind == JsonValueKind.Object && tunnel.TryGetProperty("server_ip", out var sip) ? sip.GetString() ?? "10.66.0.1" : "10.66.0.1";
        var cidr = tunnel.ValueKind == JsonValueKind.Object && tunnel.TryGetProperty("cidr", out var cidrEl) ? cidrEl.GetString() ?? "10.66.0.0/24" : "10.66.0.0/24";
        var dns = new List<string> { "1.1.1.1", "8.8.8.8" };
        if (tunnel.ValueKind == JsonValueKind.Object && tunnel.TryGetProperty("dns", out var dnsEl) && dnsEl.ValueKind == JsonValueKind.Array)
            dns = dnsEl.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList();

        var profile = new NvpConfig
        {
            Schema = "nvp-profile-v1",
            ProfileId = profileId,
            CredentialId = credentialId,
            CredentialKey = credentialKey,
            Servers = [new NvpServerEntry { Address = host, Port = port, TlsName = tlsName, CoverHost = coverHost }],
            TransportProfile = root.TryGetProperty("transport_profile", out var transportEl) ? transportEl.GetString() ?? "tls_http_cover_v1" : "tls_http_cover_v1",
            CoverProfiles = [new NvpCoverProfile { Name = "tls_http_cover_v1", Mode = "tls_http_cover_v1", Compliance = "KRot-T", BrowserGrade = false }],
            Tls = new NvpTlsConfig { Enabled = true },
            Tunnel = new NvpTunnelConfig
            {
                InterfaceName = "KRot",
                LinuxInterfaceName = "krot0",
                ClientIp = clientIp,
                ServerIp = serverIp,
                Cidr = cidr,
                Dns = dns
            },
            ListenPort = port
        };

        return profile;
    }

    private static NoraImportResult ImportKRot(string key, Action<string> log)
    {
        using var doc = JsonDocument.Parse(DecodeNoraPayload(key));
        var profile = ParseKrotProfile(doc.RootElement);
        if (doc.RootElement.TryGetProperty("display_name", out var name) && name.ValueKind == JsonValueKind.String &&
            name.GetString() is { Length: > 0 and <= 256 } label && !label.Any(char.IsControl))
            profile.ExtraFields = new() { ["display_name"] = name.Clone() };
        var dir = Path.Combine(NoraAppState.DataRoot, "profiles", Sanitize(profile.ProfileId));
        Directory.CreateDirectory(dir);
        var profilePath = Path.Combine(dir, "client-profile.json");
        File.WriteAllText(profilePath, JsonSerializer.Serialize(profile, NvpConfig.JsonOptions()));
        File.WriteAllText(Path.Combine(dir, "connection.key"), key);
        NoraAppState.SaveActiveProfilePath(profilePath);
        TryCopyPortableProfile(profilePath);
        log("Imported KRot key for " + profile.Servers[0].Address + ":" + profile.ListenPort);

        return new NoraImportResult
        {
            Protocol = "KRot",
            ClientProfilePath = profilePath,
            Message = "KRot server imported and selected."
        };
    }

    internal static string KrotDisplayName(NvpConfig profile)
    {
        if (profile.ExtraFields?.TryGetValue("display_name", out var name) == true && name.ValueKind == JsonValueKind.String &&
            name.GetString() is { Length: > 0 and <= 256 } label && !string.IsNullOrWhiteSpace(label) && !label.Any(char.IsControl))
            return NoraLogStore.Sanitize(label);
        return "KRot profile";
    }

    private static async Task<NoraImportResult> StoreExternalProfileAsync(string protocol, string text, string extension)
    {
        var dir = Path.Combine(NoraAppState.DataRoot, "external-profiles");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, protocol.ToLowerInvariant().Replace(" ", "-", StringComparison.Ordinal) + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + extension);
        File.WriteAllText(path, text);
        if (NoraSubscriptionStore.TryParseExternalProfile(text, path, protocol, out var info))
        {
            info = await NoraSubscriptionStore.EnrichExternalProfileAsync(info);
            NoraSubscriptionStore.WriteExternalProfileInfo(path, info);
        }
        return new NoraImportResult
        {
            Protocol = protocol,
            ClientProfilePath = path,
            Message = protocol + " profile imported and selected."
        };
    }

    private static string NormalizeAwgConfig(string text)
    {
        if (text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase) &&
            text.Contains("[Peer]", StringComparison.OrdinalIgnoreCase))
            return text;
        var marker = text.IndexOf("://", StringComparison.Ordinal);
        if (marker < 0)
            throw new InvalidOperationException("AWG key must contain complete [Interface] and [Peer] sections.");
        var payload = Uri.UnescapeDataString(text[(marker + 3)..].Trim());
        try
        {
            payload = payload.Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            if (decoded.Contains("[Interface]", StringComparison.OrdinalIgnoreCase) &&
                decoded.Contains("[Peer]", StringComparison.OrdinalIgnoreCase))
                return decoded;
        }
        catch
        {
        }
        throw new InvalidOperationException("The AWG URI does not contain a supported base64 [Interface]/[Peer] configuration.");
    }

    private static string DecodeNoraPayload(string key)
    {
        var payload = key["nora1.".Length..].Trim().Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(payload));
    }

    private static void TryCopyPortableProfile(string clientProfilePath)
    {
        try { File.Copy(clientProfilePath, Path.Combine(AppContext.BaseDirectory, "client-profile.json"), overwrite: true); }
        catch { }
    }

    private static string Sanitize(string value)
    {
        var chars = value.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
        var clean = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(clean) ? "profile" : clean;
    }
}
