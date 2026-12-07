using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cbr.Host;

/// <summary>
/// 一条到某个 CodeBuddy IDE 实例的连接（命名管道上的换行分隔 JSON-RPC 2.0）。
/// </summary>
/// <remarks>
/// 协议来自 IDE 的 TerminalBridgeServer：
/// <code>
/// bridge/initialize → conversation/list → conversation/attach（一条连接最多 8 个会话）
/// ← conversation/messages / conversation/state
/// → prompt/submit、prompt/cancel、permission/respond
/// </code>
/// 一个 IDE 窗口一条连接，所以多个窗口就是多个实例。断了就按 3 秒重连，直到 <see cref="DisposeAsync"/>。
/// 推送事件原样交给 <see cref="OnEvent"/>，宿主不解读消息内容。
/// </remarks>
public sealed class IdeConnection : IAsyncDisposable
{
    private const string PipePrefix = @"\\.\pipe\";
    private const int ProtocolVersion = 1;

    /// <summary>IDE 一条连接最多订阅这么多会话；超出的在 attach 时排队，前一个断开后再补。</summary>
    public const int MaxSubscriptions = 8;

    private readonly IdeInstance _instance;
    private readonly string _clientName;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _attaching = new(1, 1);
    private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _pending = [];
    private readonly HashSet<string> _subscribed = new(StringComparer.Ordinal);

    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private long _nextId;
    private Task? _loop;

    public IdeConnection(IdeInstance instance, string clientName)
    {
        _instance = instance;
        _clientName = clientName;
    }

    public IdeInstance Instance => _instance;

    /// <summary>当前连着 IDE。</summary>
    public bool IsConnected { get; private set; }

    /// <summary>连接状态变了（连上、断开）。参数是断开原因，连上时为 null。</summary>
    public event Action<bool, string?>? ConnectedChanged;

    /// <summary>IDE 推来的事件：<c>conversation/messages</c>、<c>conversation/state</c>。参数是 params 对象。</summary>
    public event Action<string, JsonObject>? OnEvent;

    /// <summary>会话列表变了（连上后、或有新订阅）。</summary>
    public event Action? ConversationsChanged;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    // ------------------------------------------------------------------ 生命周期

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(3);
            try
            {
                await ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // 连接超时也会抛 OperationCanceledException，必须和上面区分开，否则永远不重试。
                if (IsConnected) MarkDisconnected(e.Message);
                Log.Info($"ide[{_instance.Pid}] 连接失败：{e.Message}");
            }
            finally
            {
                if (IsConnected) MarkDisconnected("IDE 关闭了连接");
                ClosePipe();
            }

            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var name = _instance.Socket.StartsWith(PipePrefix, StringComparison.Ordinal)
            ? _instance.Socket[PipePrefix.Length..]
            : _instance.Socket;

        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);

        using (var connectLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connectLimit.CancelAfter(TimeSpan.FromSeconds(5));
            await pipe.ConnectAsync(connectLimit.Token).ConfigureAwait(false);
        }

        _pipe = pipe;
        _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        // 读循环必须先跑起来：后面的 initialize 要等它的回包，没人读的话永远等不到。
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, 8192, leaveOpen: true);
        var readLoop = Task.Run(() => ReadLoopAsync(reader, cancellationToken), cancellationToken);

        var init = await RequestAsync("bridge/initialize", new JsonObject
        {
            ["token"] = _instance.Token,
            ["protocolVersion"] = ProtocolVersion,
            ["client"] = new JsonObject
            {
                ["name"] = _clientName,
                ["version"] = "1.0",
                ["kind"] = "standalone",
            },
        }, TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);

        if (init is null || init["protocolVersion"] is null) throw new InvalidOperationException("bridge/initialize 没有得到答复");

        IsConnected = true;
        Log.Info($"ide[{_instance.Pid}] 已连上 {_instance.Cwd}");
        ConnectedChanged?.Invoke(true, null);
        ConversationsChanged?.Invoke();

        // 连接的生命周期就是读循环的生命周期：它返回说明 IDE 那边断了。
        await readLoop.ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) return;
            if (line.Length == 0) continue;
            OnLine(line);
        }
    }

    // ------------------------------------------------------------------ 命令

    /// <summary>IDE 那边的会话列表。没连上时返回空。</summary>
    public async Task<List<(string Id, string Title, string? UpdatedAt)>> ListConversationsAsync(int limit, CancellationToken cancellationToken = default)
    {
        var conversations = new List<(string, string, string?)>();
        if (!IsConnected) return conversations;

        var list = await RequestAsync("conversation/list", new JsonObject { ["limit"] = limit }, TimeSpan.FromSeconds(8), cancellationToken)
            .ConfigureAwait(false);

        if (list?["conversations"] is not JsonArray items) return conversations;

        foreach (var item in items)
        {
            if (item?["conversationId"] is not JsonValue value || !value.TryGetValue<string>(out var id)) continue;
            if (string.IsNullOrEmpty(id)) continue;
            var title = Text(item["title"]) ?? "";
            conversations.Add((id, title, Text(item["updatedAt"]) ?? Text(item["updated_at"])));
        }

        return conversations;
    }

    /// <summary>订阅一个会话并返回快照。已订阅过就直接问 IDE 要一次快照（幂等）。</summary>
    public async Task<JsonObject?> AttachAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        // 一台设备 attach、另一台在等名额时都会走到这里：串行跑，别让两次 attach 交错把订阅数顶过上限。
        await _attaching.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = await RequestAsync("conversation/attach", new JsonObject { ["conversationId"] = conversationId },
                TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            lock (_subscribed) _subscribed.Add(conversationId);
            return snapshot as JsonObject;
        }
        finally
        {
            _attaching.Release();
        }
    }

    public bool IsSubscribed(string conversationId)
    {
        lock (_subscribed) return _subscribed.Contains(conversationId);
    }

    /// <summary>
    /// 重新挑一遍要订阅的会话（宿主按“看的人多”排好序递进来）。没在名单里的摘掉订阅，
    /// 这样名额满了时 IDE 不会一直被某个没人看的会话占着。
    /// </summary>
    internal void Want(IReadOnlyList<string> chosen)
    {
        lock (_subscribed) _subscribed.IntersectWith(chosen);
        ConversationsChanged?.Invoke();
    }

    public async Task PromptAsync(string conversationId, string text, CancellationToken cancellationToken = default)
    {
        await RequestAsync("prompt/submit", new JsonObject
        {
            ["conversationId"] = conversationId,
            ["prompt"] = text,
        }, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        await RequestAsync("prompt/cancel", new JsonObject { ["conversationId"] = conversationId },
            TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
    }

    public async Task RespondAsync(string conversationId, string requestId, string optionId, CancellationToken cancellationToken = default)
    {
        await RequestAsync("permission/respond", new JsonObject
        {
            ["conversationId"] = conversationId,
            ["requestId"] = requestId,
            ["optionId"] = optionId,
        }, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var writer = _writer ?? throw new IOException("还没有连上 IDE");
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_pending) _pending[id] = completion;

        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        };

        try
        {
            await writer.WriteAsync(frame.ToJsonString() + "\n").ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            lock (_pending) _pending.Remove(id);
            throw new IOException("写入 IDE 失败：" + e.Message, e);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);

        try
        {
            return await completion.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{method} 超时");
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    // ------------------------------------------------------------------ 收推送

    private void OnLine(string line)
    {
        JsonNode? frame;
        try
        {
            frame = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return;
        }

        if (frame is not JsonObject root) return;

        // 有 id 的：某个请求的结果或错误。
        if (root["id"] is JsonValue idValue && TryLong(idValue, out var id))
        {
            TaskCompletionSource<JsonNode?>? completion;
            lock (_pending)
            {
                _pending.TryGetValue(id, out completion);
                _pending.Remove(id);
            }
            if (completion is null) return;

            if (root["error"] is JsonObject error)
            {
                var message = error["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : "未知错误";
                var code = error["code"] is JsonValue c && c.TryGetValue<int>(out var number) ? number : -32603;
                completion.TrySetException(new IdeException(code, message));
            }
            else
            {
                completion.TrySetResult(root["result"]);
            }

            return;
        }

        if (root["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out var method)) return;
        if (root["params"] is not JsonObject parameters) return;
        if (parameters["conversationId"] is not JsonValue conversation || !conversation.TryGetValue<string>(out var conversationId)) return;
        if (string.IsNullOrEmpty(conversationId)) return;

        try
        {
            if (method is "conversation/messages" or "conversation/state") OnEvent?.Invoke(method, parameters);
        }
        catch (Exception e)
        {
            // 界面那一侧出问题不能连累读循环，否则整条连接都要重来。
            Log.Info($"ide[{_instance.Pid}] 处理 {method} 出错：{e.Message}");
        }
    }

    private static bool TryLong(JsonValue value, out long result)
    {
        if (value.TryGetValue(out result)) return true;
        if (value.TryGetValue(out string? text) && long.TryParse(text, out result)) return true;
        result = 0;
        return false;
    }

    // ------------------------------------------------------------------ 收尾

    private void MarkDisconnected(string reason)
    {
        IsConnected = false;
        Log.Info($"ide[{_instance.Pid}] 断开：{reason}");
        ConnectedChanged?.Invoke(false, reason);
    }

    private void ClosePipe()
    {
        try { _writer?.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        try { _pipe?.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }

        _writer = null;
        _pipe = null;
        lock (_subscribed) _subscribed.Clear();

        lock (_pending)
        {
            foreach (var completion in _pending.Values) completion.TrySetException(new IOException("连接已断开"));
            _pending.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        ClosePipe();

        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        }

        _stop.Dispose();
    }
}

/// <summary>IDE 回了一个错误帧。</summary>
public sealed class IdeException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}
