namespace VelaSockets.Internal;

internal sealed class TcpPeer : Peer
{
    private readonly object _stateGate = new();
    private readonly CancellationTokenSource _read = new();
    private readonly int _idleMs, _frameMs;
    private long _idleDue, _frameDue, _pausedAt;
    private volatile TaskCompletionSource? _resume;
    private volatile bool _closed;
    private bool _waiting;

    internal CloseReason Reason { get; private set; }
    internal Exception? Error { get; private set; }
    internal override bool Paused => _resume != null;

    internal TcpPeer(ComponentRun run, Socket socket, long id, string? host = null, object? tag = null)
        : base(run, socket, id, (IPEndPoint)socket.RemoteEndPoint!, host, tag)
    {
        if (Owner.Timeouts.ReceiveIdle is { } idle)
        {
            _idleMs = Milliseconds(idle);
            _idleDue = Environment.TickCount64 + _idleMs;
        }
        if (Owner.Timeouts.Frame is { } frame) _frameMs = Milliseconds(frame);
    }

    internal bool Pause()
    {
        lock (_stateGate)
        {
            if (_closed || _resume != null) return false;
            _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pausedAt = Environment.TickCount64;
            if (_waiting) _read.CancelAfter(Timeout.Infinite);
            return true;
        }
    }

    internal bool Resume()
    {
        lock (_stateGate)
        {
            if (_closed || _resume is not { } resume) return false;
            var elapsed = Environment.TickCount64 - _pausedAt;
            if (_idleDue != 0) _idleDue += elapsed;
            if (_frameDue != 0) _frameDue += elapsed;
            _resume = null;
            if (_waiting) ArmTimeout();
            resume.TrySetResult();
            return true;
        }
    }

    internal bool Close(CloseReason reason, Exception? ex = null)
    {
        lock (_stateGate)
        {
            if (_closed) return false;
            Reason = reason;
            Error = ex;
            _closed = true;
            Sender.Seal();
            _resume?.TrySetResult();
            _resume = null;
            _read.Cancel();
        }
        return true;
    }

    internal override void TransportFailed(CloseReason reason, Exception error) => Close(reason, error);

    private void ArmTimeout()
    {
        var next = _frameDue == 0 ? _idleDue : _idleDue == 0 ? _frameDue : Math.Min(_idleDue, _frameDue);
        _read.CancelAfter(next == 0 ? Timeout.Infinite : (int)Math.Clamp(next - Environment.TickCount64, 0, int.MaxValue));
    }

    private bool BeginRead(bool partial)
    {
        lock (_stateGate)
        {
            if (_closed || _resume != null) return false;
            if (partial && _frameDue == 0 && _frameMs != 0) _frameDue = Environment.TickCount64 + _frameMs;
            _waiting = true;
            ArmTimeout();
            return true;
        }
    }

    private void EndRead()
    {
        lock (_stateGate)
        {
            _waiting = false;
            _read.CancelAfter(Timeout.Infinite);
            if (_idleMs != 0) _idleDue = (_resume == null ? Environment.TickCount64 : _pausedAt) + _idleMs;
        }
    }

    private void Fail(FailureKind kind, CloseReason reason, Exception error)
    {
        if (Close(reason, error))
            Owner.ReceiveFailed(new(Operation.Receive, kind, error.Message, Id, Copy(Remote), error,
                Host: Host, TargetPort: Remote?.Port, Tag: Tag));
    }

    internal async Task ReceiveAsync()
    {
        var options = (TcpComponent)Owner;
        bool timed = _frameMs != 0 || _idleMs != 0;
        using var registration = Run.Token.UnsafeRegister(static state =>
            ((TcpPeer)state!).Close(CloseReason.Stopped), this);
        try
        {
            // Isolate the listener and a caller's synchronization context from receive handlers.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (options.Framing.Mode == FrameMode.Raw && !timed)
            {
                await ReadStreamAsync(options.ReadBufferSize, _read.Token).ConfigureAwait(false);
                return;
            }
            using var reader = new FrameReader(options);
            var token = _read.Token;
            while (!_closed)
            {
                if (_resume is { } resume)
                {
                    await resume.Task.ConfigureAwait(false);
                    continue;
                }

                if (reader.TryRead(out var message))
                {
                    if (_frameDue != 0)
                        lock (_stateGate) _frameDue = 0;
                    Owner.Deliver(this, message.Span, Remote!);
                    continue;
                }

                if (timed && !BeginRead(reader.HasBytes)) continue;
                int count = await Socket.ReceiveAsync(reader.Writable(), SocketFlags.None, token).ConfigureAwait(false);
                if (timed) EndRead();
                if (_closed) break;
                if (count == 0)
                {
                    if (reader.HasBytes)
                        throw new FrameException(FailureKind.IncompleteFrame, "Peer closed with an incomplete TCP frame.");
                    Close(CloseReason.PeerClosed);
                    break;
                }
                Touch();
                reader.Advance(count);
            }
        }
        catch (OperationCanceledException) when (_closed || Run.Stopping)
        {
            Close(CloseReason.Stopped);
        }
        catch (OperationCanceledException)
        {
            if (_frameDue != 0 && (_idleDue == 0 || _frameDue <= _idleDue))
                Fail(FailureKind.FrameTimeout, CloseReason.FrameTimeout, new TimeoutException("Incomplete TCP frame timed out."));
            else Close(CloseReason.IdleTimeout);
        }
        catch (FrameException ex) { Fail(ex.Kind, CloseReason.ProtocolError, ex); }
        catch (Exception ex)
        {
            if (!_closed) Fail(SocketComponent.Classify(ex), CloseReason.SocketError, ex);
        }
        finally
        {
            Close(CloseReason.Stopped);
            bool drained = await Sender.DrainAsync(Reason == CloseReason.SocketError).ConfigureAwait(false);
            if (!drained) Reason = CloseReason.CloseTimeout;
            try { Socket.Shutdown(SocketShutdown.Send); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
            Socket.Dispose();
            lock (_stateGate) _read.Dispose();
        }
    }

    private async Task ReadStreamAsync(int size, CancellationToken token)
    {
        var array = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var buffer = array.AsMemory(0, size);
            while (!_closed)
            {
                if (_resume is { } gate)
                {
                    await gate.Task.ConfigureAwait(false);
                    continue;
                }
                int count = await Socket.ReceiveAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
                if (count == 0) { Close(CloseReason.PeerClosed); return; }
                Touch();
                while (_resume is { } paused) await paused.Task.ConfigureAwait(false);
                if (!_closed) Owner.Deliver(this, buffer.Span[..count], Remote!);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(array); }
    }
}
