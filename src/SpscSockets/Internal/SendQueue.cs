using SpscBuffers;

namespace SpscSockets.Internal;

// One logical producer (serialized submissions), one socket writer. The first
// item bypasses the ring. Allocate and grow the SPSC only when sends overlap.
internal sealed partial class SendQueue
{
    // Small text / prefixed messages can be encoded on the caller's stack.
    // A busy writer still encodes straight into its owned queue block.
    private const int StackWireLimit = 512;
    private readonly record struct Item(byte[] Buffer, int Length, int BodyLength,
        long RequestId, IPEndPoint? Remote, long Expires, int Sent, Receipt[]? Receipts = null, int Count = 1);

    private readonly Peer _peer;
    private readonly SocketComponent _owner;
    private readonly TcpFraming _framing;
    private readonly bool _connected;
    private readonly bool _direct, _sharedBudget;
    private readonly int _maxCount, _maxPending, _overhead;
    private readonly int _maxBody;
    private readonly int _timeoutMs;
#if NET9_0_OR_GREATER
    private readonly System.Threading.Lock _gate = new();
#else
    private readonly object _gate = new();
#endif
    private IPEndPoint? _lastEndpoint;
    private SocketAddress? _lastAddress;
    private SpscBuffer<Item>? _backlog;
    private CancellationTokenSource? _sendCancellation;
    private TaskCompletionSource? _idle;
    private int _count;
    private long _pending;
    private bool _busy, _sealed;
    private volatile bool _aborted;

    internal long PendingBytes => Volatile.Read(ref _pending);

    internal SendQueue(Peer peer)
    {
        _peer = peer;
        _owner = peer.Owner;
        _connected = _owner is TcpComponent or UdpClient;
        _sharedBudget = !_owner.SingleQueue;
        var limits = _owner.Limits;
        _maxCount = limits.MaxPendingSends;
        _maxPending = Math.Min(limits.MaxPendingBytes, limits.MaxTotalPendingBytes);
        if (_owner is TcpComponent tcp)
        {
            _framing = tcp.Framing;
            _overhead = _framing.Mode switch { FrameMode.LengthPrefix => 4, FrameMode.Lines => 1, _ => 0 };
            _maxBody = _framing.Mode == FrameMode.Raw ? int.MaxValue : tcp.MaxFrameBytes;
        }
        else _maxBody = ((UdpComponent)_owner).MaxDatagramSize;
        if (_owner.Timeouts.Send is { } timeout) _timeoutMs = Milliseconds(timeout);
        if (_timeoutMs == 0 && _owner is TcpComponent)
        {
            // A synchronous non-blocking write can consume a borrowed span directly.
            // If it cannot finish, only the unsent tail needs an owned buffer.
            peer.Socket.Blocking = false;
            _direct = true;
        }
        if (_timeoutMs > 0 || _owner is UdpServer) _sendCancellation = new();
        if (_timeoutMs == 0 && _owner is UdpComponent) _direct = true;
    }

    internal bool Submit(Payload payload, IPEndPoint? to = null)
    {
        to ??= _peer.Remote;
        int size = payload.Length;
        if (size > _maxBody) return _owner.Refuse(_peer.Id, FailureKind.TooLarge, to, _peer.Run);
        if (_framing.Mode == FrameMode.FixedSize && size != _framing.Size)
            throw new ArgumentException($"Expected exactly {_framing.Size} bytes.", nameof(payload));

        int length = checked(size + _overhead);
        FailureKind failure = default;
        long completed = 0;
        Item item = default;
        Exception? error = null;
        lock (_gate)
        {
            if (_sealed || !_owner.HasStarted)
                failure = FailureKind.NotConnected;
            else if (_count >= _maxCount || _pending + length > _maxPending
                || (_sharedBudget && !_peer.Run.TryCharge(length)))
                failure = FailureKind.QueueFull;
            else
            {
                int sent = 0;
                bool plain = payload.IsBinary && _overhead == 0;
                if (_direct && !_busy && length != 0 && (plain || length <= StackWireLimit))
                {
                    SocketError status;
                    try
                    {
                        sent = plain
                            ? WriteNow(payload.Bytes, to, out status, ref error)
                            : EncodeAndWrite(payload, size, length, to, out status, ref error, out item);
                    }
                    catch
                    {
                        if (_sharedBudget) _peer.Run.ReleaseBytes(length);
                        throw;
                    }
                    if (status == SocketError.Success && sent == length)
                    {
                        if (_sharedBudget) _peer.Run.ReleaseBytes(length);
                        if (!_owner.HasSendHandlers) return true;
                        completed = _owner.NextRequest();
                    }
                    else if (status != SocketError.Success)
                    {
                        sent = 0;
                        if (status != SocketError.WouldBlock) error ??= new SocketException((int)status);
                    }
                }
                if (completed == 0)
                {
                    if (item.Buffer is null) item = Stage(payload, size, length, sent, to);
                    _count++;
                    _pending += length;
                    if (!_sharedBudget) _peer.Run.PublishPending(_pending);
                    if (_busy) return true;
                }
                _busy = true;
            }
        }
        if (completed != 0)
        {
            // Keep _busy set while invoking events. A reentrant Send appends to
            // the same FIFO rather than recursively calling this handler.
            _owner.Sent(_peer, completed, size, to);
            if (!TryNext(out item)) return true;
        }
        else if (item.Buffer is null) return _owner.Refuse(_peer.Id, failure, to, _peer.Run);
        _ = PumpAsync(item, error);
        return true;
    }

    private int WriteNow(ReadOnlySpan<byte> bytes, IPEndPoint? target, out SocketError status, ref Exception? error)
    {
        if (!_connected) return SendDatagram(bytes, target!, out status, ref error);
        int sent = _peer.Socket.Send(bytes, SocketFlags.None, out status);
        // Never split a single datagram into a second send, even on a short write.
        if (status == SocketError.Success && sent != bytes.Length && _owner is UdpComponent)
            status = SocketError.MessageSize;
        return sent;
    }

    private int EncodeAndWrite(Payload payload, int size, int length, IPEndPoint? target,
        out SocketError status, ref Exception? error, out Item pending)
    {
        pending = default;
        Span<byte> bytes = stackalloc byte[length];
        payload.Write(bytes, _framing.Mode);
        int sent = WriteNow(bytes, target, out status, ref error);
        if (status != SocketError.Success) sent = 0;
        if (sent == length) return sent;

        // A partial write can end inside the header or even a UTF-8 character.
        // Keep the exact wire suffix. Never run a user-supplied encoder twice.
        var tail = ArrayPool<byte>.Shared.Rent(length - sent);
        bytes[sent..].CopyTo(tail);
        pending = new(tail, length, size, _owner.NextRequest(), target, 0, sent);
        return sent;
    }

    private int SendDatagram(ReadOnlySpan<byte> bytes, IPEndPoint target, out SocketError status, ref Exception? error)
    {
        try
        {
            int sent = _peer.Socket.SendTo(bytes, SocketFlags.None, Serialize(target));
            status = sent == bytes.Length ? SocketError.Success : SocketError.MessageSize;
            return sent;
        }
        catch (SocketException ex)
        {
            status = ex.SocketErrorCode;
            if (status != SocketError.WouldBlock) error = ex;
            return 0;
        }
    }

    // Only failed direct writes, encoded/framed data and overlapping sends
    // need to take ownership of a buffer. Called under the producer gate.
    private Item Stage(Payload payload, int size, int length, int sent, IPEndPoint? to)
    {
        byte[]? buffer = null;
        try
        {
            bool batchable = _busy && _timeoutMs == 0 && _owner is TcpComponent && length != 0;
            if (batchable && TryAppend(payload, size, length)) return default;
            int capacity = batchable ? BlockSize(length, _maxPending) : length - sent;
            buffer = ArrayPool<byte>.Shared.Rent(capacity);
            if (sent == 0) payload.Write(buffer.AsSpan(0, length), _framing.Mode);
            else payload.Bytes[sent..].CopyTo(buffer);
            var item = new Item(buffer, length, size, _owner.NextRequest(), to,
                _timeoutMs > 0 ? Environment.TickCount64 + _timeoutMs : 0, sent);
            if (!_busy) return item;

            // Every staged block follows all entries already in the ring.
            // A zero-length TCP write is also an ordering boundary.
            if (_tail.Buffer is not null)
            {
                Enqueue(_tail);
                _tail = default;
            }
            if (batchable) _tail = item;
            else Enqueue(item);
            return default;
        }
        catch
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            if (_sharedBudget) _peer.Run.ReleaseBytes(length);
            throw;
        }
    }

    private SocketAddress Serialize(IPEndPoint target)
    {
        if (_lastEndpoint != null && _lastEndpoint.Equals(target)) return _lastAddress!;
        _lastAddress = target.AddressFamily == AddressFamily.InterNetwork &&
            _peer.Socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(target.Address.MapToIPv6(), target.Port).Serialize()
            : target.Serialize();
        _lastEndpoint = target;
        return _lastAddress;
    }

    private void Enqueue(Item item)
    {
        _backlog ??= new SpscBuffer<Item>(8);
        if (_backlog.TryWrite(item)) return;
        // Both ends are quiescent under _gate. Relocation preserves FIFO order.
        var larger = new SpscBuffer<Item>(_backlog.Capacity * 2);
        while (_backlog.TryRead(out var next)) larger.TryWrite(next);
        larger.TryWrite(item);
        _backlog = larger;
    }

    private async Task PumpAsync(Item item, Exception? firstError)
    {
        int synchronous = 0;
        var socket = _peer.Socket;
        while (true)
        {
            if (++synchronous == 128)
            {
                synchronous = 0;
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }
            int written = 0;
            Exception? failure = firstError;
            firstError = null;
            bool canceled = _aborted;
            if (!canceled && failure == null)
            {
                try
                {
                    var token = _sendCancellation?.Token ?? default;
                    if (_timeoutMs != 0)
                    {
                        long remaining = item.Expires - Environment.TickCount64;
                        if (remaining <= 0) throw new TimeoutException("Send expired in the queue.");
                        _sendCancellation!.CancelAfter((int)remaining);
                    }

                    var data = item.Buffer.AsMemory(0, item.Length - item.Sent);
                    do
                    {
                        int sent = _connected
                            ? await socket.SendAsync(data, SocketFlags.None, token).ConfigureAwait(false)
                            : await socket.SendToAsync(data, SocketFlags.None, item.Remote!, token).ConfigureAwait(false);
                        written += sent;
                        if (sent == data.Length) break;
                        if (_owner is UdpComponent || sent == 0) throw new IOException("Incomplete socket send.");
                        data = data[sent..];
                    } while (!data.IsEmpty);
                }
                catch (Exception ex)
                {
                    canceled = _aborted;
                    failure = ex is OperationCanceledException && !canceled
                        ? new TimeoutException("Send timed out.", ex) : ex;
                }
                finally
                {
                    if (_timeoutMs > 0)
                    {
                        lock (_gate)
                        {
                            if (!_sendCancellation!.TryReset() && !_aborted)
                            {
                                _sendCancellation.Dispose();
                                _sendCancellation = new();
                            }
                        }
                    }
                }
            }

            ArrayPool<byte>.Shared.Return(item.Buffer);
            lock (_gate)
            {
                _pending -= item.Length;
                _count -= item.Count;
                // Publish the aggregate credit only once this queue can accept it.
                if (_sharedBudget) _peer.Run.ReleaseBytes(item.Length);
                else _peer.Run.PublishPending(_pending);
            }

            if (!canceled && failure != null && _owner is TcpComponent)
            {
                _aborted = true;
                Seal();
                _peer.TransportFailed(failure is TimeoutException ? CloseReason.SendTimeout : CloseReason.SocketError, failure);
            }
            if (item.Receipts is not null) CompleteBlock(item, written, failure, canceled);
            else if (failure is null && !canceled) _owner.Sent(_peer, item.RequestId, item.BodyLength, item.Remote);
            else NotifyFailure(item.RequestId, item.Remote, failure, canceled);
            if (!TryNext(out item)) return;
        }
    }

    private void NotifyFailure(long requestId, IPEndPoint? remote, Exception? failure, bool canceled)
    {
        var kind = canceled ? FailureKind.Canceled :
            failure is TimeoutException ? FailureKind.SendTimeout : SocketComponent.Classify(failure!);
        _owner.SendFailed(new(Operation.Send, kind, canceled ? "Send canceled." : failure!.Message,
            _peer.Id, Copy(remote), failure, !_aborted, requestId, _peer.Host, remote?.Port, _peer.Tag));
    }

    private bool TryNext(out Item item)
    {
        lock (_gate)
        {
            if (_backlog is not null && _backlog.TryRead(out item)) return true;
            if (_tail.Buffer is not null)
            {
                item = _tail;
                _tail = default;
                return true;
            }
            _busy = false;
            _idle?.TrySetResult();
            _idle = null;
            item = default;
            return false;
        }
    }

    internal void Seal()
    {
        lock (_gate) _sealed = true;
    }

    // No spin, no per-write task. Allocate only for a caller that actually waits.
    internal Task WaitForIdleAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled(token);
        lock (_gate)
        {
            if (!_busy) return Task.CompletedTask;
            _idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task.WaitAsync(token);
        }
    }

    internal async ValueTask<bool> DrainAsync(bool abort = false)
    {
        Task? wait = null;
        lock (_gate)
        {
            _sealed = true;
            if (_busy) wait = (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        bool expired = false;
        if (wait is not null)
        {
            if (abort) Abort();
            if (!abort && _owner.Timeouts.Close is { } timeout)
            {
                try { await wait.WaitAsync(timeout).ConfigureAwait(false); }
                catch (TimeoutException) { expired = true; Abort(); }
            }
            await wait.ConfigureAwait(false);
        }
        _sendCancellation?.Dispose();
        return !expired;
    }

    private void Abort()
    {
        lock (_gate)
        {
            _aborted = true;
            if (_sendCancellation is { } cts) cts.Cancel();
            else _peer.Socket.Dispose();
        }
    }
}
