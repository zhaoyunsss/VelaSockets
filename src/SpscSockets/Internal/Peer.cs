namespace SpscSockets.Internal;

internal class Peer
{
    private readonly long _connected = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _created = DateTimeOffset.UtcNow;
    private long _received;
    public volatile object? Tag;

    internal ComponentRun Run { get; }
    internal SocketComponent Owner => Run.Owner;
    internal Socket Socket { get; }
    internal long Id { get; }
    internal IPEndPoint Local { get; }
    internal IPEndPoint? Remote { get; }
    internal string? Host { get; }
    internal SendQueue Sender { get; }
    internal virtual bool Paused => false;

    internal Peer(ComponentRun run, Socket socket, long id, IPEndPoint? remote, string? host = null,
        object? tag = null, IPEndPoint? local = null)
    {
        Run = run;
        Socket = socket;
        Id = id;
        Local = local ?? (IPEndPoint)socket.LocalEndPoint!;
        Remote = remote;
        Host = host;
        Tag = tag;
        Sender = new SendQueue(this);
    }

    internal void Touch() => Volatile.Write(ref _received, Stopwatch.GetTimestamp());

    internal TimeSpan IdleFor
    {
        get
        {
            long received = Volatile.Read(ref _received);
            return Stopwatch.GetElapsedTime(received == 0 ? _connected : received);
        }
    }

    internal ConnectionInfo Info()
    {
        var received = Volatile.Read(ref _received);
        return new(Id, Copy(Local), Copy(Remote), Host, Tag, _created, Stopwatch.GetElapsedTime(_connected),
            received == 0 ? null : _created + Stopwatch.GetElapsedTime(_connected, received),
            Sender.PendingBytes, Paused);
    }

    internal virtual void TransportFailed(CloseReason reason, Exception error) { }
}
