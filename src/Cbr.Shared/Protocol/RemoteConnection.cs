using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Cbr.Security;

namespace Cbr.Protocol;

/// <summary>
/// The conversation inside a secure channel: method calls with answers, events, and the frames that carry raw data.
/// Both sides use the same class; which methods a side answers is what makes it a host or a device.
/// Register the handlers, then call <see cref="Start"/>.
/// </summary>
public sealed class RemoteConnection : IAsyncDisposable
{
    private const int HighPriorityJsonMaxBytes = 4 * 1024;
    /// <summary>Maximum time a single frame send may block on a stalled socket before the connection is declared dead.</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);
    private delegate Task<byte[]> RequestHandler(JsonElement parameters, CancellationToken cancellationToken);

    private readonly SecureChannel _channel;
    private readonly PrioritySendGate _sendGate = new();
    private readonly ConcurrentDictionary<string, RequestHandler> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Action<JsonElement>> _notifications = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<TimeSpan>> _pings = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _reusableSendCts;
    private long _nextId;
    private int _started;
    private int _disposed;
    private volatile FrameCompressionKind _compression = FrameCompressionKind.None;
    private volatile int _compressThreshold = FrameCodec.DefaultThreshold;
    private volatile int _maxPayloadBytes = SecureChannel.MaxMessageLength;
    private long _lastRttTicks;

    public RemoteConnection(SecureChannel channel) => _channel = channel;

    /// <summary>The device at the other end.</summary>
    public DevicePublicKey Peer => _channel.Peer;
    public DeviceDescription PeerDescription => _channel.PeerDescription;

    /// <summary>A data frame arrived. Called on the receiving thread, in order: copy and return.</summary>
    public Action<FrameHeader, ReadOnlyMemory<byte>>? DataReceived { get; set; }

    /// <summary>
    /// When set, senders waiting for the send gate are resumed on the thread pool instead of being run inline
    /// by the send that releases them.
    /// </summary>
    /// <remarks>
    /// A host multiplexes several secure channels over one connection: a reader thread that is waiting to send must
    /// not be made to deliver another tunnel's frame inline, or two tunnels can wait on each other forever.
    /// </remarks>
    public bool WakeSendersAsynchronously
    {
        get => _sendGate.WakeAsynchronously;
        set => _sendGate.WakeAsynchronously = value;
    }

    /// <summary>Completes when the connection has ended, for whatever reason.</summary>
    public Task Completion => _completion.Task;

    /// <summary>The most recently measured round-trip time from <see cref="PingAsync"/>, or null before the first pong.</summary>
    public TimeSpan? LastRtt => Interlocked.Read(ref _lastRttTicks) is > 0 and var ticks ? TimeSpan.FromTicks(ticks) : null;

    /// <summary>Applies the protocol parameters negotiated during <c>hello</c>.</summary>
    public void ConfigureNegotiatedProtocol(FrameCompressionKind compression, int compressThreshold = FrameCodec.DefaultThreshold, int? maxPayloadBytes = null)
    {
        _compression = compression;
        _compressThreshold = Math.Max(64, compressThreshold);
        _maxPayloadBytes = Math.Clamp(maxPayloadBytes ?? SecureChannel.MaxMessageLength, SecureChannel.MaxMessageLength, FrameCodec.MaxDecompressedLength);
    }

    /// <summary>Answers calls of <paramref name="method"/>. An exception from the handler goes back as an error; a <see cref="RemoteException"/> with its own code.</summary>
    public void Handle<TParams, TResult>(string method, JsonTypeInfo<TParams> parameters, JsonTypeInfo<TResult> result,
        Func<TParams, CancellationToken, Task<TResult>> handler)
    {
        _requests[method] = async (json, cancellationToken) =>
        {
            if (json.ValueKind == JsonValueKind.Undefined) throw new RemoteException(RemoteProtocol.InvalidParams, "Parameters are missing.");
            TParams? value;
            try { value = json.Deserialize(parameters); }
            catch (JsonException e) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
            if (value is null) throw new RemoteException(RemoteProtocol.InvalidParams, "Parameters are missing.");
            return JsonSerializer.SerializeToUtf8Bytes(await handler(value, cancellationToken).ConfigureAwait(false), result);
        };
    }

    /// <summary>Answers calls that take no parameters.</summary>
    public void Handle<TResult>(string method, JsonTypeInfo<TResult> result, Func<CancellationToken, Task<TResult>> handler) =>
        _requests[method] = async (_, cancellationToken) => JsonSerializer.SerializeToUtf8Bytes(await handler(cancellationToken).ConfigureAwait(false), result);

    /// <summary>Listens to the event <paramref name="method"/>. Called on the receiving thread, in order.</summary>
    public void On<TParams>(string method, JsonTypeInfo<TParams> parameters, Action<TParams> handler)
    {
        _notifications[method] = json =>
        {
            if (json.Deserialize(parameters) is { } value) handler(value);
        };
    }

    /// <summary>Begins receiving. Everything registered before this is in place for the first message.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0) _ = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>
    /// Calls a method on the other side and waits for its answer. Throws <see cref="RemoteException"/> for an error answer
    /// and <see cref="IOException"/> when the connection ends first.
    /// </summary>
    public async Task<TResult> RequestAsync<TParams, TResult>(string method, TParams parameters, JsonTypeInfo<TParams> parametersType,
        JsonTypeInfo<TResult> resultType, CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        using var registration = cancellationToken.UnsafeRegister(static (state, token) =>
            ((TaskCompletionSource<JsonElement>)state!).TrySetCanceled(token), answer);
        try
        {
            _ = SendRequestAsync();
            var json = await answer.Task.ConfigureAwait(false);
            return json.Deserialize(resultType) ?? throw new RemoteException(RemoteProtocol.InternalError, "The answer is empty.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }

        async Task SendRequestAsync()
        {
            try
            {
                await SendJsonAsync(FrameType.Request, writer =>
                {
                    writer.WriteNumber("id", id);
                    writer.WriteString("method", method);
                    writer.WritePropertyName("params");
                    JsonSerializer.Serialize(writer, parameters, parametersType);
                }, cancellationToken).ConfigureAwait(false);
                if (_closed.IsCancellationRequested) answer.TrySetException(new IOException("The connection ended."));
            }
            catch (OperationCanceledException e) { answer.TrySetCanceled(e.CancellationToken); }
            catch (Exception e) { answer.TrySetException(e); }
        }
    }

    /// <summary>Sends an event: nothing comes back.</summary>
    public ValueTask NotifyAsync<TParams>(string method, TParams parameters, JsonTypeInfo<TParams> parametersType, CancellationToken cancellationToken = default) =>
        SendJsonAsync(FrameType.Notification, writer =>
        {
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            JsonSerializer.Serialize(writer, parameters, parametersType);
        }, cancellationToken);

    /// <summary>Sends a data frame on a channel.</summary>
    public ValueTask SendDataAsync(FrameType type, uint channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        SendFrameAsync(new FrameHeader(type, DefaultFlags(type), channel), payload, cancellationToken);

    /// <summary>Sends a high-priority droppable <see cref="FrameType.Ping"/> frame and awaits the peer's <see cref="FrameType.Pong"/>.</summary>
    public async Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default)
    {
        var stamp = Stopwatch.GetTimestamp();
        while (!_pings.TryAdd(stamp, new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously)))
        {
            stamp++;
        }
        try
        {
            var payload = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(payload, stamp);
            await SendFrameAsync(new FrameHeader(FrameType.Ping, FrameFlags.Droppable | FrameFlags.HighPriority, 0), payload, cancellationToken).ConfigureAwait(false);
            if (_closed.IsCancellationRequested) throw new IOException("The connection ended.");
            return await _pings[stamp].Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pings.TryRemove(stamp, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Finish(new IOException("The connection was closed."));
        try { await _channel.DisposeAsync().ConfigureAwait(false); } catch { }
        try { _reusableSendCts?.Dispose(); } catch (ObjectDisposedException) { }
        try { _closed.Dispose(); } catch (ObjectDisposedException) { }
    }

    private static FrameFlags DefaultFlags(FrameType type) =>
        type is FrameType.Input or FrameType.Ack or FrameType.StreamWindow ? FrameFlags.HighPriority
        : type is FrameType.Ping or FrameType.Pong ? FrameFlags.Droppable | FrameFlags.HighPriority
        : FrameFlags.None;

    private async ValueTask SendJsonAsync(FrameType type, Action<Utf8JsonWriter> write, CancellationToken cancellationToken)
    {
        using var buffer = new PooledBufferWriter(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        var written = buffer.WrittenMemory;
        var flags = written.Length <= HighPriorityJsonMaxBytes ? FrameFlags.HighPriority : FrameFlags.None;
        await SendFrameAsync(new FrameHeader(type, flags, 0), written, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SendFrameAsync(FrameHeader header, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(header.IsHighPriority, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!FrameCodec.TryPackPooled(header, payload.Span, _compression, _compressThreshold, _maxPayloadBytes, out var buffer, out var length))
            {
                throw new RemoteException(RemoteProtocol.MessageTooLarge,
                    $"A message of {payload.Length:N0} bytes is too large for the remote link (at most {_maxPayloadBytes:N0} bytes, compressed into {SecureChannel.MaxMessageLength:N0}).");
            }
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                CancellationTokenSource? transientLimit = null;
                CancellationTokenSource sendLimit;
                if (!cancellationToken.CanBeCanceled)
                {
                    if (_reusableSendCts is null || !_reusableSendCts.TryReset())
                    {
                        _reusableSendCts?.Dispose();
                        _reusableSendCts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                    }
                    sendLimit = _reusableSendCts;
                }
                else
                {
                    // A caller can drop a queued request, but interrupting an encrypted record mid-write
                    // can invalidate the shared connection's record sequence for every other caller.
                    transientLimit = header.Type == FrameType.Request
                        ? CancellationTokenSource.CreateLinkedTokenSource(_closed.Token)
                        : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
                    sendLimit = transientLimit;
                }

                sendLimit.CancelAfter(SendTimeout);
                try
                {
                    await _channel.SendAsync(buffer.AsMemory(0, length), sendLimit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_closed.IsCancellationRequested && (header.Type == FrameType.Request || !cancellationToken.IsCancellationRequested))
                {
                    // Stalled/half-open socket: tear down the dead connection so callers reconnect.
                    _ = Task.Run(() => DisposeAsync().AsTask());
                    throw new IOException("The connection timed out while sending.");
                }
                finally
                {
                    if (transientLimit is not null)
                    {
                        transientLimit.Dispose();
                    }
                    else
                    {
                        // Disarm timeout timer before returning to idle so TimerQueue has no active entry.
                        sendLimit.CancelAfter(Timeout.InfiniteTimeSpan);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        Exception end = new IOException("The other side closed the connection.");
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                byte[]? message;
                try
                {
                    message = await _channel.ReceiveAsync(_closed.Token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    end = e is OperationCanceledException ? new IOException("The connection was closed.") : e;
                    break;
                }

                if (message is null) break;

                if (!FrameHeader.TryRead(message, out var header)) throw new IOException("A frame is too short.");
                var payload = message.AsMemory(FrameHeader.Length);
                if (header.Flags.HasFlag(FrameFlags.Compressed))
                {
                    payload = FrameCodec.Decompress(payload.Span);
                }

                switch (header.Type)
                {
                    case FrameType.Request:
                        DispatchRequest(payload);
                        break;
                    case FrameType.Response:
                        CompleteResponse(payload);
                        break;
                    case FrameType.Notification:
                        DispatchNotification(payload);
                        break;
                    case FrameType.Ping:
                        if (payload.Length >= 8)
                        {
                            var echo = payload.Slice(0, 8).ToArray();
                            _ = SendFrameAsync(new FrameHeader(FrameType.Pong, FrameFlags.Droppable | FrameFlags.HighPriority, 0), echo, _closed.Token).AsTask();
                        }
                        break;
                    case FrameType.Pong:
                        if (payload.Length >= 8)
                        {
                            var sentStamp = BinaryPrimitives.ReadInt64LittleEndian(payload.Span);
                            var rtt = Stopwatch.GetElapsedTime(sentStamp);
                            Interlocked.Exchange(ref _lastRttTicks, Math.Max(1, rtt.Ticks));
                            if (_pings.TryRemove(sentStamp, out var waiter)) waiter.TrySetResult(rtt);
                        }
                        break;
                    case FrameType.Output or FrameType.Record or FrameType.Input or FrameType.Ack or FrameType.Snapshot
                        or FrameType.StreamData or FrameType.StreamEnd or FrameType.StreamWindow:
                        DataReceived?.Invoke(header, payload);
                        break;
                    default:
                        // A newer peer may send what this one does not know; only what it marked as optional may be skipped.
                        if (!header.Flags.HasFlag(FrameFlags.Droppable)) throw new IOException($"Unknown frame type 0x{(byte)header.Type:X2}.");
                        break;
                }
            }
        }
        catch (Exception e)
        {
            end = e is OperationCanceledException ? new IOException("The connection was closed.") : e;
        }
        Finish(end);
    }

    private void DispatchRequest(ReadOnlyMemory<byte> payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("A message is not an object.");
        if (!root.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var id)) return;
        var method = root.TryGetProperty("method", out var name) ? name.GetString() ?? "" : "";
        var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
        _ = AnswerAsync(id, method, parameters);
    }

    private void DispatchNotification(ReadOnlyMemory<byte> payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("A message is not an object.");
        if (root.TryGetProperty("method", out var name)
            && _notifications.TryGetValue(name.GetString() ?? "", out var listener)
            && root.TryGetProperty("params", out var noteParams))
        {
            listener(noteParams);
        }
    }

    private void CompleteResponse(ReadOnlyMemory<byte> payload)
    {
        using var document = JsonDocument.Parse(payload);
        var response = document.RootElement;
        if (response.ValueKind != JsonValueKind.Object) throw new JsonException("A message is not an object.");
        if (!response.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var id) || !_pending.TryGetValue(id, out var answer)) return;
        if (response.TryGetProperty("error", out var error))
        {
            var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var number) ? number : RemoteProtocol.InternalError;
            answer.TrySetException(new RemoteException(code, error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : ""));
        }
        else if (response.TryGetProperty("result", out var result))
        {
            answer.TrySetResult(result.Clone());
        }
    }

    private async Task AnswerAsync(long id, string method, JsonElement parameters)
    {
        byte[]? result = null;
        (int Code, string Message)? error = null;
        try
        {
            if (!_requests.TryGetValue(method, out var handler)) throw new RemoteException(RemoteProtocol.MethodNotFound, $"Unknown method '{method}'.");
            result = await handler(parameters, _closed.Token).ConfigureAwait(false);
        }
        catch (RemoteException e) { error = (e.Code, e.Message); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { error = (RemoteProtocol.InternalError, e.Message); }
        try
        {
            try
            {
                await SendAnswerAsync(id, result, error).ConfigureAwait(false);
            }
            catch (RemoteException e) when (e.Code == RemoteProtocol.MessageTooLarge && error is null)
            {
                // The answer does not fit in a frame: say so, or the caller would wait for it forever.
                await SendAnswerAsync(id, null, (RemoteProtocol.MessageTooLarge,
                    $"The answer to '{method}' is {result!.Length:N0} bytes, too large for the remote link.")).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or RemoteException) { }
    }

    private ValueTask SendAnswerAsync(long id, byte[]? result, (int Code, string Message)? error) =>
        SendJsonAsync(FrameType.Response, writer =>
        {
            writer.WriteNumber("id", id);
            if (error is { } failure)
            {
                writer.WriteStartObject("error");
                writer.WriteNumber("code", failure.Code);
                writer.WriteString("message", failure.Message);
                writer.WriteEndObject();
            }
            else
            {
                writer.WritePropertyName("result");
                writer.WriteRawValue(result!);
            }
        }, _closed.Token);

    private void Finish(Exception reason)
    {
        try { _closed.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var answer in _pending.Values) answer.TrySetException(new IOException("The connection ended before the answer arrived.", reason));
        foreach (var ping in _pings.Values) ping.TrySetException(new IOException("The connection ended before the pong arrived.", reason));
        _completion.TrySetResult();
    }

    /// <summary>
    /// Serializes outgoing frames while letting high-priority frames (small control RPCs, Ping/Pong) jump ahead of
    /// waiting bulk data frames when the wire is busy. When uncontended, acquires synchronously with zero allocation.
    /// </summary>
    private sealed class PrioritySendGate
    {
        private readonly object _lock = new();
        private readonly Queue<Waiter> _high = new();
        private readonly Queue<Waiter> _normal = new();
        private bool _busy;

        /// <summary>Resume waiters on the thread pool rather than inline in <see cref="Release"/> (see <see cref="RemoteConnection.WakeSendersAsynchronously"/>).</summary>
        public bool WakeAsynchronously { get; set; }

        private sealed class Waiter : TaskCompletionSource
        {
            public CancellationTokenRegistration Registration;
            public Waiter(bool runAsynchronously)
                : base(runAsynchronously ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None) { }
        }

        public ValueTask WaitAsync(bool highPriority, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled(cancellationToken);
            lock (_lock)
            {
                if (!_busy)
                {
                    _busy = true;
                    return ValueTask.CompletedTask;
                }
                var waiter = new Waiter(WakeAsynchronously);
                (highPriority ? _high : _normal).Enqueue(waiter);
                if (cancellationToken.CanBeCanceled)
                {
                    waiter.Registration = cancellationToken.Register(static state =>
                    {
                        var (gate, w, ct) = ((PrioritySendGate, Waiter, CancellationToken))state!;
                        lock (gate._lock)
                        {
                            w.TrySetCanceled(ct);
                        }
                    }, (this, waiter, cancellationToken));
                }
                return new ValueTask(waiter.Task);
            }
        }

        public void Release()
        {
            while (true)
            {
                Waiter? next = null;
                lock (_lock)
                {
                    if (_high.Count > 0)
                    {
                        next = _high.Dequeue();
                    }
                    else if (_normal.Count > 0)
                    {
                        next = _normal.Dequeue();
                    }
                    else
                    {
                        _busy = false;
                        return;
                    }
                }
                next.Registration.Dispose();
                if (next.TrySetResult()) return;
            }
        }
    }

    /// <summary>An <see cref="IBufferWriter{T}"/> backed by <see cref="ArrayPool{T}.Shared"/> for allocation-free JSON writing.</summary>
    private sealed class PooledBufferWriter(int initialCapacity) : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        private int _index;

        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _index);

        public void Advance(int count) => _index += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_index);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_index);
        }

        private void EnsureCapacity(int sizeHint)
        {
            var needed = Math.Max(sizeHint, 256);
            if (_buffer.Length - _index >= needed) return;
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _index + needed));
            _buffer.AsSpan(0, _index).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = next;
        }

        public void Dispose()
        {
            var buf = _buffer;
            _buffer = [];
            if (buf.Length > 0) ArrayPool<byte>.Shared.Return(buf);
        }
    }
}

/// <summary>The first exchange on a connection: both sides say what they speak and can do.</summary>
public static class RemoteHello
{
    /// <summary>Host side: answers <c>hello</c> with <paramref name="own"/> and negotiates frame compression.</summary>
    public static void Answer(RemoteConnection connection, HelloMessage own, Action<HelloMessage>? received = null) =>
        connection.Handle(RemoteProtocol.Hello, RemoteJsonContext.Default.HelloMessage, RemoteJsonContext.Default.HelloMessage, (theirs, _) =>
        {
            var chosenCompression = theirs.Transport is not null && own.Transport is not null
                ? NegotiateCompression(own.Transport.Compression, theirs.Transport.Compression)
                : null;
            var threshold = Math.Max(own.Transport?.CompressThreshold ?? FrameCodec.DefaultThreshold, theirs.Transport?.CompressThreshold ?? FrameCodec.DefaultThreshold);
            int? maxPayload = own.Transport?.MaxPayloadBytes is { } ownPayload && theirs.Transport?.MaxPayloadBytes is { } theirPayload
                ? Math.Min(ownPayload, theirPayload)
                : null;
            var negotiation = new TransportNegotiation
            {
                FrameVersion = 2,
                Compression = chosenCompression is not null ? [chosenCompression] : null,
                CompressThreshold = threshold,
                MaxPayloadBytes = maxPayload,
            };
            connection.ConfigureNegotiatedProtocol(FrameCodec.ParseKind(chosenCompression), threshold, maxPayload);

            received?.Invoke(theirs);
            return Task.FromResult(new HelloMessage
            {
                Protocol = RemoteProtocol.Version,
                AppVersion = own.AppVersion,
                Capabilities = own.Capabilities,
                Transport = negotiation,
            });
        });

    /// <summary>Device side: sends <paramref name="own"/>, applies any transport negotiation from the host's answer, and returns the host's message.</summary>
    public static async Task<HelloMessage> SendAsync(RemoteConnection connection, HelloMessage own, CancellationToken cancellationToken = default)
    {
        var answer = await connection.RequestAsync(RemoteProtocol.Hello, own, RemoteJsonContext.Default.HelloMessage, RemoteJsonContext.Default.HelloMessage, cancellationToken).ConfigureAwait(false);
        if (answer.Transport is { } transport)
        {
            var chosen = transport.Compression?.FirstOrDefault();
            connection.ConfigureNegotiatedProtocol(
                FrameCodec.ParseKind(chosen),
                transport.CompressThreshold ?? FrameCodec.DefaultThreshold,
                transport.MaxPayloadBytes);
        }
        return answer;
    }

    /// <summary>The features both sides have.</summary>
    public static IReadOnlySet<string> Shared(HelloMessage a, HelloMessage b) =>
        a.Capabilities.Intersect(b.Capabilities, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

    private static string? NegotiateCompression(IReadOnlyList<string>? hostList, IReadOnlyList<string>? deviceList)
    {
        if (hostList is not { Count: > 0 } || deviceList is not { Count: > 0 }) return null;
        foreach (var preferred in hostList)
        {
            if (deviceList.Any(c => string.Equals(c, preferred, StringComparison.OrdinalIgnoreCase))
                && FrameCodec.ParseKind(preferred) != FrameCompressionKind.None)
            {
                return FrameCodec.NameOf(FrameCodec.ParseKind(preferred));
            }
        }
        return null;
    }
}
