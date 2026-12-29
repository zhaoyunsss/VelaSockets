namespace SpscSockets.Internal;

/// <summary>
/// One lifetime per start. A stop reference plus the startup/loop reference keep
/// the run alive. Additional workers (accepted sockets, dials) join before use.
/// Only the last worker publishes shutdown, after its own events have returned.
/// </summary>
internal sealed class ComponentRun
{
    private readonly CancellationTokenSource _stop = new();
    private int _refs = 2;
    private long _pendingBytes;

    internal ComponentRun(SocketComponent owner) => (Owner, Token) = (owner, _stop.Token);
    internal SocketComponent Owner { get; }
    internal CancellationToken Token { get; }
    internal bool Started { get; set; }
    internal bool Stopping => Token.IsCancellationRequested || Owner.State == ServiceState.Stopping;
    internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal long PendingBytes => Volatile.Read(ref _pendingBytes);

    internal bool TryCharge(int bytes)
    {
        long limit = Owner.Limits.MaxTotalPendingBytes;
        long current = PendingBytes;
        // Never temporarily overdraw the budget. A concurrent sender should
        // not see an over-limit charge that is about to be rolled back.
        while (current + bytes <= limit)
        {
            long seen = Interlocked.CompareExchange(ref _pendingBytes, current + bytes, current);
            if (seen == current) return true;
            current = seen;
        }
        return false;
    }

    internal void ReleaseBytes(int bytes) => Interlocked.Add(ref _pendingBytes, -bytes);

    // With one queue, the producer gate already protects the component limit.
    // Only publish pending bytes when a submission actually requires staging.
    internal void PublishPending(long value) => Volatile.Write(ref _pendingBytes, value);
    internal void Retain() => Interlocked.Increment(ref _refs);

    internal void Cancel()
    {
        try { _stop.Cancel(); }
        finally { Release(); }
    }

    internal void Release()
    {
        if (Interlocked.Decrement(ref _refs) != 0) return;
        _stop.Dispose();
        Owner.Finished(this);
    }

    internal void FailStart()
    {
        Owner.RequestStop(this);
        Release();
    }
}
