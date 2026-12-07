using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Cbr.Host;

namespace Cbr.Host.Tests;

/// <summary>
/// 假的 IDE 窗口：在命名管道上按 TerminalBridgeServer 的协议答话。
/// </summary>
/// <remarks>
/// 只实现宿主要用到的那几个方法：<c>bridge/initialize</c>、<c>conversation/attach</c>，其余一律回空对象。
/// 快照是现编的；<see cref="SetMessages"/> 换了内容之后，下一次 attach 才看得到。
/// </remarks>
internal sealed class FakeIde : IAsyncDisposable
{
    private readonly string _pipe;
    private readonly List<NamedPipeServerStream> _servers = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly object _writerGate = new();
    private JsonArray _messages;
    private Stream? _writer;

    public FakeIde(string directory, params JsonObject[] messages)
    {
        PipeName = "cbr-test-" + Guid.NewGuid().ToString("N");
        _pipe = Path.Combine(@"\\.\pipe\", PipeName);
        _messages = new JsonArray([.. messages]);
        Instance = new IdeInstance(Environment.ProcessId, _pipe, "test-token", directory, DateTimeOffset.UtcNow, true);
        _ = Task.Run(() => ServeAsync(_stop.Token));
    }

    public IdeInstance Instance { get; }

    public string PipeName { get; }

    /// <summary>下一次 attach 会给的快照。</summary>
    public void SetMessages(params JsonObject[] messages) => Volatile.Write(ref _messages, new JsonArray([.. messages]));
    public static JsonObject Message(string id, string content) => new()
    {
        ["id"] = id,
        ["messageType"] = "assistant",
        ["content"] = content,
    };

    /// <summary>一直等到有人连上；宿主断了就接着等下一次（和真 IDE 一样，一个窗口可能被连好几次）。</summary>
    private async Task ServeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return;
            }

            lock (_servers) _servers.Add(server);
            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                server.Dispose();
                return;
            }

            using var reader = new StreamReader(server, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, 8192, leaveOpen: true);
            // 管道上回包和推送可能来自两个线程（拉列表与推增量），写的时候串行。
            var writer = (Stream)server;
            Volatile.Write(ref _writer, writer);
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null) break;
                    Answer(writer, line);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
            finally
            {
                Volatile.Write(ref _writer, null);
                server.Dispose();
            }
        }
    }

    private void Write(Stream writer, JsonObject frame)
    {
        Fail.Mark(frame.ToJsonString());
        var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString() + "\n");
        lock (_writerGate)
        {
            writer.Write(bytes);
            writer.Flush();
        }
    }

    private void Answer(Stream writer, string line)
    {
        var frame = JsonNode.Parse(line) as JsonObject;
        if (frame is null) return;
        if (frame["id"] is not JsonValue idValue || !idValue.TryGetValue(out long id)) return;

        var method = frame["method"] is JsonValue methodValue && methodValue.TryGetValue(out string? name) ? name : "";
        var parameters = frame["params"] as JsonObject ?? [];

        JsonNode? result = method switch
        {
            "bridge/initialize" => new JsonObject
            {
                ["protocolVersion"] = 1,
                ["clientId"] = "fake-ide",
            },
            "conversation/attach" => new JsonObject
            {
                ["snapshot"] = new JsonObject
                {
                    ["conversationId"] = parameters["conversationId"]?.DeepClone(),
                    ["messages"] = Volatile.Read(ref _messages).DeepClone(),
                },
            },
            _ => new JsonObject(),
        };

        Write(writer, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
    }

    /// <summary>IDE 推来一条事件（<c>conversation/messages</c> 之类）。</summary>
    public void Push(string method, JsonObject parameters)
    {
        var writer = Volatile.Read(ref _writer) ?? throw new InvalidOperationException("宿主还没连上这条假 IDE。");
        Write(writer, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
        });
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        List<NamedPipeServerStream> servers;
        lock (_servers) servers = [.. _servers];
        foreach (var server in servers)
        {
            try { server.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }

        try { await Task.Delay(50).ConfigureAwait(false); } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
