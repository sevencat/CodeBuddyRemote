using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cbr.Security;
using Cbr.Transport;

namespace Cbr.Relay;

/// <summary>登录时拿到的一组令牌。</summary>
public sealed record RelayCredentials(string DeviceId, string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt)
{
    public bool Expired => ExpiresAt - TimeSpan.FromMinutes(1) < DateTimeOffset.UtcNow;
}

/// <summary>GET /v1/devices 里的一台设备。</summary>
public sealed record RelayDevice(string Id, string Name, string Kind, bool Online, bool Current, DateTimeOffset? LastSeenAt);

/// <summary>中转的所有毛病都抛这个。</summary>
public sealed class RelayException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 中转客户端：只做 HTTP 与 WebSocket，安全通道在外层（<see cref="SecureChannel"/>）。
/// 与 Octopus 的自托管中继同形，但签名标签是 <c>cbr-relay/1 …</c>。
/// </summary>
public sealed class RelayClient(DeviceIdentity identity, Uri relay, string? accessToken = null) : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private HttpClient? _http;

    public Uri Relay { get; } = relay;

    /// <summary>同一个地址换成 ws/wss，给 WebSocket 用。</summary>
    public static Uri WebSocketAddress(Uri httpAddress, string path) =>
        new UriBuilder(httpAddress) { Scheme = httpAddress.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws", Path = path }.Uri;
    public string? AccessToken { get; } = accessToken;
    public DeviceIdentity Identity { get; } = identity;

    private HttpClient Http => _http ??= new HttpClient { Timeout = RequestTimeout };

    // ---------------------------------------------------------------- 登录

    /// <summary>用访问密钥 + 本机密钥登录。中转把设备名原样记下来，监控界面上看得见。</summary>
    public async Task<RelayCredentials> LoginWithAccessKeyAsync(string accessKey, string deviceName, string kind = "desktop", CancellationToken cancellationToken = default)
    {
        var challenge = (await PostAsync("v1/auth/key/challenge", new JsonObject(), null, cancellationToken).ConfigureAwait(false))["challenge"]?.GetValue<string>()
            ?? throw new RelayException("中转没有给出挑战。");
        var challengeBytes = Convert.FromBase64String(challenge);
        var body = new JsonObject
        {
            ["accessKey"] = accessKey.Trim(),
            ["challenge"] = challenge,
            ["deviceName"] = deviceName,
            ["kind"] = kind,
            ["platform"] = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "Other",
            ["appVersion"] = typeof(RelayClient).Assembly.GetName().Version?.ToString(3) ?? "0",
            ["publicKey"] = Convert.ToBase64String(Identity.PublicKey.Bytes),
            ["signature"] = Convert.ToBase64String(Identity.Sign(SHA256.HashData([.. "cbr-relay/1 key-login\n"u8, .. challengeBytes]))),
        };
        var answer = await PostAsync("v1/auth/key", body, null, cancellationToken).ConfigureAwait(false);
        return Credentials(answer);
    }

    /// <summary>用保存下来的刷新令牌续期；失败（中转重启过、令牌被作废）返回 null，调用方应重新输入访问密钥。</summary>
    public async Task<RelayCredentials?> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        try
        {
            var answer = await PostAsync("v1/auth/token", new JsonObject { ["grantType"] = "refresh_token", ["refreshToken"] = refreshToken }, null, cancellationToken).ConfigureAwait(false);
            return Credentials(answer);
        }
        catch (RelayException)
        {
            return null;
        }
    }

    public async Task RevokeAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        using var response = await Http.PostAsync(new Uri(Relay, "v1/auth/revoke"),
            new StringContent(new JsonObject { ["refreshToken"] = refreshToken }.ToJsonString(), Encoding.UTF8, "application/json"), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RelayDevice>> GetDevicesAsync(CancellationToken cancellationToken = default)
    {
        var answer = await GetAsync("v1/devices", cancellationToken).ConfigureAwait(false);
        return answer["devices"] is JsonArray list
            ? [.. list.OfType<JsonObject>().Select(item => new RelayDevice(
                item["id"]?.GetValue<string>() ?? "",
                item["name"]?.GetValue<string>() ?? "",
                item["kind"]?.GetValue<string>() ?? "desktop",
                item["online"]?.GetValue<bool>() ?? false,
                item["current"]?.GetValue<bool>() ?? false,
                item["lastSeenAt"] is { } seen && seen.AsValue().TryGetValue<DateTimeOffset>(out var at) ? at : null))]
            : [];
    }

    // ---------------------------------------------------------------- 计算机一侧

    /// <summary>
    /// 打开 /v1/host 并登记：中转先给一个随机数，本机用它签名，证明这个令牌确实是这台计算机的。
    /// 返回已连上的 WebSocket 与中转给的随机数（base64），调用方随后循环读取“connect”通知。
    /// </summary>
    public async Task<(ClientWebSocket Socket, string Nonce)> OpenHostAsync(IReadOnlyList<string> features, CancellationToken cancellationToken = default)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.SetRequestHeader("Authorization", "Bearer " + Token);
        try
        {
            await socket.ConnectAsync(WebSocketAddress(Relay, "v1/host"), cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException e)
        {
            socket.Dispose();
            throw new RelayException($"连不上中转的 /v1/host：{e.Message}", e);
        }
        try
        {
            var challenge = await ReceiveJsonAsync(socket, cancellationToken).ConfigureAwait(false)
                ?? throw new RelayException("中转在登记前就断开了。");
            var nonce = Convert.FromBase64String(challenge["nonce"]?.GetValue<string>() ?? throw new RelayException("中转没给随机数。"));
            var register = new JsonObject
            {
                ["type"] = "register",
                ["publicKey"] = Convert.ToBase64String(Identity.PublicKey.Bytes),
                ["signature"] = Convert.ToBase64String(Identity.Sign(SHA256.HashData([.. "cbr-relay/1 host\n"u8, .. nonce]))),
                ["features"] = new JsonArray([.. features.Select(feature => JsonValue.Create(feature))]),
            };
            await socket.SendAsync(Encoding.UTF8.GetBytes(register.ToJsonString()), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            var answer = await ReceiveJsonAsync(socket, cancellationToken).ConfigureAwait(false)
                ?? throw new RelayException("中转拒绝了登记。");
            if (answer["type"]?.GetValue<string>() != "registered") throw new RelayException("中转没有确认登记。");
            return (socket, Convert.ToBase64String(nonce));
        }
        catch
        {
            socket.Abort();
            socket.Dispose();
            throw;
        }
    }

    /// <summary>一条登记连接上的一条通知（“connect”/“features”）。连接关了返回 null。</summary>
    public static async Task<JsonObject?> ReadHostMessageAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            return await ReceiveJsonAsync(socket, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>主机登记时签的东西，供测试或诊断用。</summary>
    internal static void UseTunnelTags(bool tagged) => HostSession.UseTunnelTags(tagged);

    public static byte[] HostSignature(string publicKeyBase64, byte[] nonce) =>
        SHA256.HashData([.. "cbr-relay/1 host\n"u8, .. nonce]);

    // ---------------------------------------------------------------- 设备一侧

    /// <summary>
    /// 请求一条通往 <paramref name="hostDeviceId"/> 的隧道，然后作为设备端连上去。
    /// 请求里带的 random 是给宿主的证明：宿主核对签名，确认“connect”确实来自这台设备，而不是中转的错觉；
    /// 连 WebSocket 时再签一次名字，中转据此确认“要连的就是这台设备自己”。
    /// </summary>
    public async Task<IMessageTransport> OpenTunnelAsync(string hostDeviceId, CancellationToken cancellationToken = default)
    {
        var random = RandomNumberGenerator.GetBytes(32);
        var nonce = Convert.ToBase64String(random);
        var request = new JsonObject
        {
            ["hostDeviceId"] = hostDeviceId,
            ["nonce"] = nonce,
        };
        var answer = await PostAsync("v1/tunnels", request, Token, cancellationToken).ConfigureAwait(false);
        var tunnelId = answer["tunnel"]?.GetValue<string>() ?? throw new RelayException("中转没有给出隧道编号。");
        var signature = Identity.Sign(RelayServer.TunnelLabel(host: false, tunnelId, Identity.Id, hostDeviceId, nonce));
        // 直接拼字符串：new Uri(base, relative) 会把 "?role=…" 当成路径的一部分编码成 %3F，路由就认不出隧道号了。
        var builder = new UriBuilder(Relay) { Path = $"/v1/tunnel/{tunnelId}", Query = $"role=device&signature={Uri.EscapeDataString(Convert.ToBase64String(signature))}" };
        builder.Scheme = Relay.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        builder.Port = Relay.Port;
        var address = builder.Uri;
        try
        {
            return await WebSocketTransport.ConnectAsync(address, cancellationToken, "Bearer " + Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException or IOException)
        {
            throw new RelayException($"连不上隧道 {tunnelId[..Math.Min(8, tunnelId.Length)]}：{e.Message}", e);
        }
    }

    // ---------------------------------------------------------------- 工具

    private string Token => AccessToken ?? throw new RelayException("还没有登录中转。");

    private static RelayCredentials Credentials(JsonObject answer)
    {
        var access = answer["accessToken"]?.GetValue<string>() ?? throw new RelayException("中转没有给出访问令牌。");
        return new RelayCredentials(
            answer["deviceId"]?.GetValue<string>() ?? "",
            access,
            answer["refreshToken"]?.GetValue<string>() ?? "",
            DateTimeOffset.UtcNow.AddSeconds(answer["expiresIn"]?.GetValue<int>() ?? 0));
    }

    private async Task<JsonObject> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Relay, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> PostAsync(string path, JsonObject body, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Relay, path))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonObject? json = null;
        try { json = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
        if (response.IsSuccessStatusCode) return json ?? new JsonObject();
        var error = json?["error"]?.GetValue<string>() ?? $"HTTP {(int)response.StatusCode}";
        var message = json?["message"]?.GetValue<string>() ?? text;
        throw new RelayException(error switch
        {
            "invalid_access_key" => "访问密钥不对。",
            "device_limit" => message,
            "host_offline" => "那台计算机不在线。",
            "unauthorized" => "登录已过期，请重新输入访问密钥。",
            "invalid_challenge" => "登录挑战过期了，请重试。",
            _ => $"{error}：{message}",
        });
    }

    private static async Task<JsonObject?> ReceiveJsonAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var length = 0;
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close) return null;
            length += received.Count;
            if (received.EndOfMessage) break;
            if (length == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
        }
        return JsonNode.Parse(buffer.AsSpan(0, length)) as JsonObject;
    }

    public void Dispose() => _http?.Dispose();
}
