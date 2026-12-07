using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Cbr.Desktop.Data;
using Cbr.Protocol;
using Cbr.Security;
using Cbr.Transport;

namespace Cbr.Desktop.Tests.Fakes;

/// <summary>
/// 进程内假宿主：接收端以为自己在走中转，其实对面就是这里。
/// </summary>
/// <remarks>
/// 握手、hello、请求/事件走的都是产品代码里那套 <see cref="SecureChannel"/> + <see cref="RemoteConnection"/>，
/// 只是把「中转 + 隧道」换成 <see cref="InMemoryTransport.CreatePair"/>，所以这里验证出来的收发行为对真链路同样成立。
/// 宿主那一头按 <c>Cbr.Host</c> 的 <c>TunnelDevice.ServeAsync</c> 的写法来：应答安全通道 → 应答 hello → 测试登记的处理。
/// </remarks>
internal sealed class FakeHost : IHostLinkFactory, IAsyncDisposable
{
    private readonly DeviceIdentity _identity = DeviceIdentity.Create();
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>宿主这一端连上来之后才有；接收端 <c>RequestAsync</c> 回来时它一定已就绪。</summary>
    public RemoteConnection? Connection { get; private set; }

    /// <summary>已经连上来过几次（断线重连要看这个）。</summary>
    public int AcceptCount;

    /// <summary>每次连上都调一遍，用来登记 <c>Handle</c> / <c>On</c>。</summary>
    public Action<RemoteConnection>? Setup { get; set; }

    /// <summary>宿主收下过的方法，收下一个记一个：测「接收端发出去的东西到底出没出门」。</summary>
    public ConcurrentDictionary<string, int> Handled { get; } = new(StringComparer.Ordinal);

    /// <summary>宿主这一端收下的请求（方法名 → 收到的参数）：测「发出去的东西到没到、参数对不对」。</summary>
    public ConcurrentDictionary<string, JsonNode?> Received { get; } = new(StringComparer.Ordinal);

    /// <summary>给一句话就让提交报这个错（模拟宿主拒绝）；null 表示照常收下。</summary>
    public string? SubmitError { get; set; }

    /// <summary>
    /// 登记一个请求处理。处理器先记一笔（<see cref="Received"/> 里是收到的原文），再按 <paramref name="handler"/> 应答。
    /// </summary>
    public void Handle<TParams, TResult>(RemoteConnection connection, string method,
        JsonTypeInfo<TParams> parameters, JsonTypeInfo<TResult> result, Func<TParams, CancellationToken, Task<TResult>> handler)
        where TParams : class
    {
        connection.Handle(method, parameters, result, (request, token) =>
        {
            Handled[method] = Handled.GetValueOrDefault(method) + 1;
            Received[method] = JsonNode.Parse(JsonSerializer.Serialize(request, parameters));
            return handler(request, token);
        });
    }

    /// <summary>下次连接直接抛这个（模拟宿主离线、网络断了）；返回 null 就正常连。</summary>
    public Func<HostLinkException?>? FailWith { get; set; }

    public Task<RemoteConnection> ConnectAsync(DesktopSettings settings, Uri relay, DeviceIdentity identity, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref AcceptCount);

        if (FailWith?.Invoke() is { } failure) return Task.FromException<RemoteConnection>(failure);

        var (client, server) = InMemoryTransport.CreatePair();
        return Task.Run(() => ServeAsync(client, server, cancellationToken));
    }

    /// <summary>让出执行权两次：排在其它线程上的应答先落地，再继续。</summary>
    private static async Task YieldAfterAnswerAsync()
    {
        await Task.Yield();
        await Task.Yield();
    }

    /// <summary>
    /// 接收端这一头：先按 <c>HostConnection</c> 的做法走安全通道与 hello，再把连接交给调用方。
    /// 安全通道只在本地用，所以不挑身份说明与对端预期。
    /// </summary>
    private async Task<RemoteConnection> ServeAsync(InMemoryTransport client, InMemoryTransport server, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);

        _ = Task.Run(() => ServeHostAsync(server, linked.Token), CancellationToken.None);

        var channel = await SecureChannel.ConnectAsync(client, _identity, new DeviceDescription("假接收端", DeviceKind.Desktop), PeerExpectation.AnyForPairing, cancellationToken: linked.Token)
            .ConfigureAwait(false);
        var connection = new RemoteConnection(channel);
        connection.Start();

        var hello = await RemoteHello.SendAsync(connection, new HelloMessage
        {
            AppVersion = "0.0.0-test",
            Capabilities = [SessionMethods.ProjectList],
            Transport = TransportNegotiation.CreateDefault(),
        }, linked.Token).ConfigureAwait(false);

        if (!hello.Capabilities.Contains("sessions/1"))
            throw new InvalidOperationException("假宿主不该走到这里：它声明了 sessions/1。");

        // 真链路里接收端要过中转、要等宿主隧道收下 hello，路上比这里慢得多；
        // 进程内管道几乎是瞬时的，宿主那边排着的应答（项目列表等）可能比「返回连接 → 连接层 Start」还早到，
        // 那时这一头还没挂监听。多让两次，让接收端先开始收，再让它看到连接。
        await YieldAfterAnswerAsync().ConfigureAwait(false);

        return connection;
    }

    private async Task ServeHostAsync(InMemoryTransport server, CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            var channel = await SecureChannel.AcceptAsync(server, _identity, new DeviceDescription("假宿主", DeviceKind.Cloud), AcceptAll.Instance, cancellationToken)
                .ConfigureAwait(false);
            var connection = new RemoteConnection(channel);

            RemoteHello.Answer(connection, new HelloMessage
            {
                AppVersion = "0.0.0-test",
                Capabilities = ["sessions/1"],
                Transport = TransportNegotiation.CreateDefault(),
            });

            Setup?.Invoke(connection);
            connection.Start();
            Connection = connection;

            await connection.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 测试收工时拆连接是正常路径，其余失败由接收端那一侧表现出来。
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        if (Connection is { } connection) await connection.DisposeAsync().ConfigureAwait(false);
        _identity.Dispose();
    }
}

/// <summary>假宿主不设防：过了安全通道密钥校验就放行。</summary>
internal sealed class AcceptAll : IAcceptPolicy
{
    public static AcceptAll Instance { get; } = new();

    public AcceptDecision Decide(PeerOffer offer) => AcceptDecision.Accept;
}
