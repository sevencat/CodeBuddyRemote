using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cbr.Security;
using Cbr.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Cbr.Relay;

/// <summary>请求不合法时抛出的错误，由路由层转成对应的状态码与 JSON。</summary>
public sealed class RelayHttpError(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// 自建轻量中转。形状沿用 Octopus 的自托管中继（/v1/info、/v1/auth/key*、/v1/host、/v1/tunnels、/v1/tunnel/{id}），
/// 但标签换成了 cbr-relay/1，只做“把端到端加密的字节从一边搬到另一边”，不拆包、不转码。
/// </summary>
public sealed class RelayServer : IAsyncDisposable
{
    private const int CloseBadRegistration = 4401;

    private readonly RelayServerOptions _options;
    private readonly RelayState _state;
    private WebApplication? _app;
    private CancellationTokenSource? _stop;

    public RelayServer(RelayServerOptions options)
    {
        _options = options;
        _state = new RelayState(Path.Combine(options.StateDirectory, "relay-state.json")) { MaxDevices = options.MaxDevices };
        AccessKey = AccessKeyStore.LoadOrCreate(options.StateDirectory, options.AccessKey);
    }

    /// <summary>访问密钥：接收端第一次登录时输入它。</summary>
    public string AccessKey { get; }

    public bool Running => _app is not null;

    /// <summary>正在监听的端口；未启动时为 0。</summary>
    public int Port { get; private set; }

    /// <summary>实际监听的地址：端口被指定时无效，退回系统选端口时它会变成 0。</summary>
    public IPAddress ListenAddress { get; private set; } = IPAddress.Any;

    public RelaySnapshot Snapshot() => _state.Snapshot();

    /// <summary>
    /// 在 <paramref name="address"/> 上监听，<paramref name="port"/> 为 0 时由系统选一个。
    /// 固定端口被占用时退回到系统选端口，不让监控窗口因为端口冲突起不来。
    /// </summary>
    public async Task StartAsync(IPAddress address, int port, CancellationToken cancellationToken = default)
    {
        try
        {
            await StartCoreAsync(address, port, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) when (port != 0)
        {
            // 上一次失败留下的 app / 取消源先收干净，再让系统挑端口。
            _stop?.Dispose();
            _stop = null;
            _app = null;
            await StartCoreAsync(address, 0, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StartCoreAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        if (_app is not null) return;
        _state.Load();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var builder = WebApplication.CreateSlimBuilder();
        // 中转不写日志文件：运行状况由快照与事件流（监控界面）呈现，这里把框架的日志全关掉。
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
            kestrel.Listen(address, port);
        });
        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        Map(app);
        await app.StartAsync(_stop.Token).ConfigureAwait(false);
        Port = new Uri(app.Urls.First()).Port;
        ListenAddress = address;
        _app = app;
        _state.AddEvent(RelayEventKind.ServerStarted, $"中转在 {address}:{Port} 开始监听");
    }

    public async Task StopAsync()
    {
        var app = _app;
        if (app is null) return;
        _app = null;
        try { await app.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        await app.DisposeAsync().ConfigureAwait(false);
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        Port = 0;
        _state.AddEvent(RelayEventKind.ServerStopped, "中转已停止");
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    // ---------------------------------------------------------------- 路由

    private void Map(WebApplication app)
    {
        if (_options.AllowOnlyLocalNetwork)
        {
            // 默认只认本机与内网：中转放行的是端到端密文，但把入口也收紧总没坏处。
            app.Use(async (context, next) =>
            {
                if (context.Connection.RemoteIpAddress is { } address && !LocalNetwork.IsLocal(address))
                {
                    context.Response.StatusCode = 403;
                    await context.Response.WriteAsJsonAsync(new { error = "not_allowed" }).ConfigureAwait(false);
                    return;
                }
                await next(context).ConfigureAwait(false);
            });
        }

        app.Use(async (context, next) =>
        {
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (RelayHttpError error)
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = error.Status;
                    await context.Response.WriteAsJsonAsync(new { error = error.Code, message = error.Message }).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = 500;
                    await context.Response.WriteAsJsonAsync(new { error = "internal_error" }).ConfigureAwait(false);
                }
            }
        });

        app.MapGet("/v1/info", () => Results.Json(new
        {
            protocol = 2,
            mode = "self-hosted",
            name = "Cbr Relay",
            auth = new[] { "access_key" },
            transports = new[] { "ws" },
        }));

        app.MapPost("/v1/auth/key/challenge", () => Results.Json(new
        {
            challenge = _state.BeginKeyChallenge(),
            expiresIn = 120,
        }));

        app.MapPost("/v1/auth/key", async (HttpContext context) =>
        {
            var body = await ReadJsonAsync(context.Request);
            var key = RelayProof.TryParsePublicKey(Text(body, "publicKey"))
                ?? throw new RelayHttpError(400, "invalid_public_key", "公钥不是 65 字节的 P-256 点。");
            if (Text(body, "accessKey") is not { } given || !CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(AccessKey)))
            {
                _state.AddEvent(RelayEventKind.LoginFailed, $"来自 {context.Connection.RemoteIpAddress} 的登录密钥不对");
                throw new RelayHttpError(401, "invalid_access_key", "访问密钥不对。");
            }
            var challenge = Text(body, "challenge") ?? "";
            if (!_state.TryTakeChallenge(challenge, out var challengeBytes))
                throw new RelayHttpError(400, "invalid_challenge", "挑战已过期或被别的设备用过。");
            if (!RelayProof.VerifySignature(Text(body, "publicKey"), Text(body, "signature"), RelayProof.KeyLoginHash(challengeBytes)))
                throw new RelayHttpError(400, "invalid_signature", "签名对不上。");
            var kind = Text(body, "kind") == "phone" ? "phone" : "desktop";
            var name = Clip(Text(body, "deviceName") ?? key.DeviceId, 64) ?? key.DeviceId;
            var device = _state.RegisterLogin(key, name, kind, Clip(Text(body, "platform"), 32), Clip(Text(body, "appVersion"), 32))
                ?? throw new RelayHttpError(409, "device_limit", $"设备数已达上限（{_options.MaxDevices}）。");
            lock (device) _state.IssueTokenLocked(device);
            return Results.Json(TokenBody(device));
        });

        app.MapPost("/v1/auth/token", async (HttpContext context) =>
        {
            var body = await ReadJsonAsync(context.Request);
            if (Text(body, "grantType") != "refresh_token")
                throw new RelayHttpError(400, "unsupported_grant_type", "只支持 refresh_token。");
            var pair = _state.Refresh(Text(body, "refreshToken"))
                ?? throw new RelayHttpError(400, "invalid_grant", "刷新令牌无效或已被用过。");
            return Results.Json(new
            {
                accessToken = pair.AccessToken,
                refreshToken = pair.RefreshToken,
                expiresIn = pair.ExpiresIn,
                deviceId = pair.DeviceId,
            });
        });

        app.MapPost("/v1/auth/revoke", async (HttpContext context) =>
        {
            var body = await ReadJsonAsync(context.Request);
            _state.Revoke(Text(body, "refreshToken"));
            context.Response.StatusCode = 204;
        });

        app.MapGet("/v1/devices", (HttpContext context) =>
        {
            var caller = Authorize(context);
            var devices = _state.Snapshot().Devices.Select(device => new
            {
                id = device.Id,
                name = device.Name,
                kind = device.Kind,
                online = device.Online,
                current = device.Id == caller.Id,
                passwordAccess = false,
                createdAt = device.FirstSeenAt,
                lastSeenAt = device.LastSeenAt,
            });
            return Results.Json(new { devices });
        });

        app.Map("/v1/host", HostEndpoint);
        app.MapPost("/v1/tunnels", (Delegate)((HttpContext context) => OpenTunnelAsync(context)));
        app.Map("/v1/tunnel/{id}", TunnelEndpoint);

        app.MapFallback((HttpContext context) =>
        {
            context.Response.StatusCode = 404;
            return context.Response.WriteAsJsonAsync(new { error = "not_found" });
        });
    }

    // ---------------------------------------------------------------- 计算机登记

    private async Task RunHostAsync(HttpContext context)
    {
        var device = Authorize(context);
        var features = FeaturesFromQuery(context.Request.Query["features"]);
        var token = _stop?.Token ?? CancellationToken.None;
        var nonce = RandomNumberGenerator.GetBytes(32);
        // 客户端在 HTTP 头的查询串里先带上登记签名：这样密钥不对可以直接回 401，不必先升级成 WebSocket 再关。
        if (context.Request.Query["signature"].ToString() is { Length: > 0 } early
            && !RelayProof.VerifySignature(PublicKeyOf(device), early, RelayProof.HostHash(nonce)))
        {
            _state.AddEvent(RelayEventKind.LoginFailed, $"{device.Name} 登记签名不正确");
            throw new RelayHttpError(401, "invalid_signature", "登记签名不正确。");
        }

        using var socket = await AcceptWebSocketAsync(context).ConfigureAwait(false);
        // 登记截止时间只管“登记”这一步：这个作用域一结束，计时器就撤掉，
        // 不会在之后它长期当隧道宿主端时把连接连带取消。
        (byte[] Bytes, WebSocketMessageType Type) first;
        using (var registration = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            registration.CancelAfter(_options.SocketRegistrationTimeout);
            await RelaySocket.SendTextAsync(socket, new JsonObject { ["type"] = "challenge", ["nonce"] = Convert.ToBase64String(nonce) }, registration.Token).ConfigureAwait(false);
            if (await RelaySocket.ReceiveAsync(socket, 8 * 1024, registration.Token).ConfigureAwait(false) is not { } received)
                return;
            first = received;
        }
        JsonNode? register;
        try { register = JsonNode.Parse(first.Bytes); }
        catch (JsonException) { return; }
        var publicKey = RelayProof.TryParsePublicKey(register?["publicKey"]?.GetValue<string>());
        if (register?["type"]?.GetValue<string>() != "register"
            || publicKey is null
            || !publicKey.Equals(device.PublicKey)
            || !RelayProof.VerifySignature(register["publicKey"]?.GetValue<string>(), register["signature"]?.GetValue<string>(), RelayProof.HostHash(nonce)))
        {
            await RelaySocket.CloseAsync(socket, CloseBadRegistration, "bad registration").ConfigureAwait(false);
            _state.AddEvent(RelayEventKind.LoginFailed, $"{device.Name} 登记签名不正确");
            return;
        }

        var session = new HostSession(socket, Convert.ToBase64String(nonce), device.Id);
        session.Features = Features(register, features);
        _state.HostOnline(device, session);
        try
        {
            await session.SendAsync(new JsonObject { ["type"] = "registered", ["deviceId"] = device.Id }, token).ConfigureAwait(false);
            while (true)
            {
                if (await RelaySocket.ReceiveAsync(socket, RelaySocket.MaxMessageBytes, token).ConfigureAwait(false) is not { } said) break;
                // 这条连接同时是若干条隧道的宿主端：每一帧按末尾的隧道标签分给各自的隧道，密文中转不碰。
                if (said.Type == WebSocketMessageType.Binary)
                {
                    if (!HostSession.Tagged)
                    {
                        // 没开标签：字节原样给对应的那条隧道（测试里直连中转的宿主端就是这种）。
                        if (session.Attached.Count != 1) continue;
                        var only = session.Attached.First();
                        if (!only.TryEnqueue(said.Bytes)) break;
                        _state.CountToDevice(only.Tunnel, said.Bytes.Length);
                        continue;
                    }
                    if (!session.ForwardFromHost(said.Bytes, out var source) || source is null) continue;
                    _state.CountToDevice(source.Tunnel, said.Bytes.Length);
                    continue;
                }
                JsonNode? message;
                try { message = JsonNode.Parse(said.Bytes); }
                catch (JsonException) { continue; }
                switch (message?["type"]?.GetValue<string>())
                {
                    case "features":
                        session.Features = Features(message, session.Features);
                        break;
                    case "pong":
                        break;
                    default:
                        // 未知消息忽略：协议向前兼容。
                        break;
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException or IOException or OperationCanceledException)
        {
        }
        finally
        {
            // 隧道还在的话，主机这条连接断了就是它身上所有隧道都断了。
            foreach (var endpoint in session.Attached) endpoint.MarkBroken();
            _state.HostOffline(device, session);
            try
            {
                // 主机关掉了读方向，隧道随后还会把已收到的帧往这条连接里写；直接 Abort 会把它们连队列一起丢光。
                // 所以先半关写方向，给写循环一点点把队列发完的时间，再收尾。
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", drain.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
            {
            }
            session.Release();
        }
    }

    /// <summary>计算机说它支持哪些能力；没说的话返回 null，交给 HTTP 查询串里的值。</summary>
    private static string PublicKeyOf(RelayState.DeviceRecord device) =>
        device.PublicKey is { } key ? Convert.ToBase64String(key.Bytes) : "";

    private static IReadOnlyList<string> Features(JsonNode? message, IReadOnlyList<string> fallback)
    {
        if (message?["features"] is not JsonArray list) return fallback;
        var features = list.Select(item => item?.GetValue<string>() ?? "").Where(text => text.Length > 0).Take(32).ToList();
        return features.Count > 0 ? features : fallback;
    }

    private static IReadOnlyList<string> FeaturesFromQuery(string? text) =>
        string.IsNullOrEmpty(text) ? [] : [.. text.Split(',').Select(part => part.Trim()).Where(part => part.Length > 0).Take(32)];

    // ---------------------------------------------------------------- 开隧道

    private async Task<IResult> OpenTunnelAsync(HttpContext context)
    {
        var device = Authorize(context);
        var body = await ReadJsonAsync(context.Request);
        var hostId = Text(body, "hostDeviceId");
        if (string.IsNullOrEmpty(hostId)) throw new RelayHttpError(400, "invalid_params", "缺少 hostDeviceId。");
        var address = context.Connection.RemoteIpAddress?.ToString() ?? "?";
        var deviceNonce = Text(body, "nonce");
        var tunnel = _state.OpenTunnel(hostId, device, address, deviceNonce, out var reason);
        if (tunnel is null)
            throw new RelayHttpError(404, reason ?? "host_offline", "那台计算机不在线。");
        var session = tunnel.Host.Host ?? throw new RelayHttpError(404, "host_offline", "那台计算机已经下线了。");
        var offer = new JsonObject
        {
            ["type"] = "connect",
            ["tunnel"] = tunnel.Id,
            ["hostNonce"] = tunnel.HostNonce,
            ["from"] = device.Name,
            // 这条隧道在宿主登记连接上的号：之后宿主发来的帧都带它，中转据此分给这条隧道。
            ["channel"] = session.ChannelOf(tunnel.Id),
        };
        try
        {
            await session.SendAsync(offer, _stop?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException or IOException or OperationCanceledException)
        {
            _state.EndTunnel(tunnel, "通知宿主失败");
            throw new RelayHttpError(404, "host_offline", "那台计算机刚刚断开了。");
        }
        return Results.Json(new { tunnel = tunnel.Id }, statusCode: 201);
    }

    // ---------------------------------------------------------------- 隧道

    /// <summary>
    /// 设备端连上来。宿主端不连接这里：宿主登记（/v1/host）时的那条连接就是隧道的宿主端，
    /// 中转从那条连接里读主机发来的帧、往里写发给主机的帧。
    /// </summary>
    private async Task RunTunnelAsync(HttpContext context, string id)
    {
        var device = Authorize(context);
        var tunnel = _state.FindTunnel(id) ?? throw new RelayHttpError(404, "tunnel_not_found", "没有这条隧道。");
        if (tunnel.EndedAt is not null) throw new RelayHttpError(404, "tunnel_not_found", "隧道已关闭。");
        if (!ReferenceEquals(tunnel.Device, device)) throw new RelayHttpError(403, "not_your_tunnel", "这条隧道不是你的。");
        var host = tunnel.Host.Host ?? throw new RelayHttpError(404, "host_offline", "那台计算机已经下线了。");

        // 设备端必须带签名：中转据此确认“要连的就是这台设备自己”。先验签名再谈忙不忙——
        // 否则别人拿这条隧道的号乱试，也能从 409/401 的差异里探出隧道是否存在。
        if (!RelayProof.VerifySignature(
                PublicKeyOf(device),
                context.Request.Query["signature"].ToString(),
                TunnelLabel(host: false, tunnel.Id, device.Id, tunnel.Host.Id, tunnel.DeviceNonce)))
        {
            throw new RelayHttpError(401, "invalid_signature", "隧道签名不正确。");
        }

        // 一条宿主的登记连接可以同时当几条隧道的宿主端：多台设备同时看同一台计算机，谁也不顶掉谁。

        using var socket = await AcceptWebSocketAsync(context).ConfigureAwait(false);
        var token = _stop?.Token ?? CancellationToken.None;
        tunnel.DeviceSocket = socket;

        var deviceEnd = new TunnelEndpoint(tunnel, isHost: false);
        var hostEnd = new TunnelEndpoint(tunnel, isHost: true);
        var channel = host.ChannelOf(tunnel.Id);
        deviceEnd.Peer = hostEnd;
        hostEnd.Peer = deviceEnd;
        tunnel.DeviceEnd = deviceEnd;
        tunnel.HostEnd = hostEnd;
        host.Attach(hostEnd, channel);

        deviceEnd.Start(_state);
        hostEnd.Start(_state);

        try
        {
            while (true)
            {
                if (await RelaySocket.ReceiveAsync(socket, _options.MaxMessageBytes, token).ConfigureAwait(false) is not { } received) break;
                // 字节数按“收到”记：不管对面还有没有在读，这条消息都已经在隧道里走过了。
                if (received.Type == WebSocketMessageType.Binary) _state.CountFromDevice(tunnel, received.Bytes.Length);
                // 设备发来的消息要排进宿主端的队列，由宿主端的写循环交给登记连接。
                if (!hostEnd.TryEnqueue(received.Bytes) || deviceEnd.Broken) break;
            }
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException or IOException or OperationCanceledException)
        {
        }
        finally
        {
            // 先让两边的写循环把已收到的消息发完，再收尾。
            hostEnd.Finish();
            deviceEnd.Finish();
            await deviceEnd.DisposeAsync().ConfigureAwait(false);
            await hostEnd.DisposeAsync().ConfigureAwait(false);
            host.Detach(hostEnd);
            _state.EndTunnel(tunnel, "一端断开");
        }
    }

    // ---------------------------------------------------------------- 工具

    /// <summary>从 <c>Authorization: Bearer …</c> 认出调用者；不认识的令牌一律 401。</summary>
    private RelayState.DeviceRecord Authorize(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..].Trim() : null;
        var device = _state.FindDeviceByToken(token) ?? throw new RelayHttpError(401, "unauthorized", "令牌无效或已过期。");
        if (device.TokenExpiresAt is { } expires && expires < DateTimeOffset.UtcNow)
            throw new RelayHttpError(401, "unauthorized", "令牌已过期，请续期。");
        return device;
    }

    private static async Task<JsonNode?> ReadJsonAsync(HttpRequest request)
    {
        try
        {
            return await JsonNode.ParseAsync(request.Body).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new RelayHttpError(400, "invalid_json", "请求体不是 JSON。");
        }
    }

    private static string? Text(JsonNode? body, string name)
    {
        try { return body?[name]?.GetValue<string>(); }
        catch (Exception e) when (e is InvalidOperationException or FormatException) { return null; }
    }

    private static string? Clip(string? text, int max) =>
        string.IsNullOrEmpty(text) ? text : text.Length <= max ? text : text[..max];

    private object TokenBody(RelayState.DeviceRecord device) => new
    {
        accessToken = device.Token,
        refreshToken = device.RefreshToken,
        expiresIn = device.TokenExpiresAt is { } expires ? Math.Max(0, (int)(expires - DateTimeOffset.UtcNow).TotalSeconds) : 0,
        deviceId = device.Id,
        account = new { id = "self", name = "本机" },
    };

    /// <summary>本机的局域网地址，监控界面上给人抄。</summary>
    public static IReadOnlyList<IPAddress> LocalAddresses()
    {
        List<IPAddress> result = [];
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var info in nic.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.AddressFamily == AddressFamily.InterNetwork) result.Add(info.Address);
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        return result;
    }


    /// <summary>隧道两端签名用的文本：<c>cbr-relay/1 tunnel\n</c> 加上连接的角色、隧道、两端设备与随机数。</summary>
    public static byte[] TunnelLabel(bool host, string tunnelId, string deviceId, string hostDeviceId, string? nonce) =>
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"cbr-relay/1 tunnel\n{(host ? "host" : "device")}\n{tunnelId}\n{deviceId}\n{hostDeviceId}\n{nonce}"));

    private static async Task<WebSocket> AcceptWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) throw new RelayHttpError(400, "websocket_required", "这里要 WebSocket。");
        return await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
    }

    private Task HostEndpoint(HttpContext context) => RunHostAsync(context);

    private Task TunnelEndpoint(HttpContext context) => RunTunnelAsync(context, (string)context.Request.RouteValues["id"]!);
}
