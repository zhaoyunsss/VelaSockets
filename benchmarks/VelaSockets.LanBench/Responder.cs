namespace VelaSockets.LanBench;

// Only an explicitly authorized machine may connect. The data sender's port
// is confirmed on the established control channel before any replies are sent.
internal sealed class Responder : IDisposable
{
    private readonly Scenario _case;
    private readonly IPAddress _peer;
    private readonly byte[] _data;
    private readonly TransferCheck _check;
    private readonly TcpServer? _server;
    private readonly UdpNode? _node;
    private readonly Socket? _listener;
    private readonly TaskCompletionSource<(long Id, int Port)> _connected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Socket? _socket;
    private Task? _read;
    private volatile IPEndPoint? _expected;
    private Exception? _failure;
    private long _id;
    internal int Port { get; }

    internal Responder(Trial trial, IPAddress bind, IPAddress peer, byte[] data)
    {
        _case = trial.Case;
        _peer = peer;
        _data = data;
        _check = new(data);
        if (trial.LibraryServer)
        {
            if (_case.Datagram)
            {
                _node = new UdpNode(bind.ToString(), 0);
                _node.OnError += Fail;
                _node.OnReceive += m =>
                {
                    if (m.Data.Length != _case.Size || !m.Remote.Equals(_expected)) return;
                    if (!m.Reply(m.Data)) throw new IOException("UDP reply rejected.");
                };
                _node.Start();
                Port = _node.GetLocalAddress()!.Port;
            }
            else
            {
                _server = new TcpServer(bind.ToString(), 0)
                {
                    NoDelay = true, Framing = _case.Text ? TcpFraming.LengthPrefix : TcpFraming.Raw,
                    MaxFrameBytes = 65536
                };
                _server.Limits.MaxConnections = 1;
                _server.OnAccept += info => { if (!info.Remote.Address.Equals(peer)) info.Reject(); };
                _server.OnConnect += info => _connected.TrySetResult((info.ConnectionId, info.Remote!.Port));
                _server.OnError += Fail;
                _server.OnReceive += Receive;
                _server.Start();
                Port = _server.GetLocalAddress()!.Port;
            }
        }
        else if (_case.Datagram)
        {
            _socket = Udp();
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            _socket.Bind(new IPEndPoint(bind, 0));
            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        }
        else
        {
            _listener = Tcp();
            _listener.Bind(new IPEndPoint(bind, 0));
            _listener.Listen(1);
            Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
        }
    }

    internal void Begin(int port)
    {
        _expected = new(_peer, port);
        if (_server != null)
        {
            var result = _connected.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            if (result.Port != port) throw new IOException("Unexpected TCP peer.");
            _id = result.Id;
        }
        if (_listener != null)
        {
            using var timeout = new CancellationTokenSource(Deadline);
            _socket = _listener.AcceptAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            _listener.Dispose();
            if (!_expected.Equals(_socket.RemoteEndPoint)) throw new IOException("Unexpected TCP peer.");
            _socket.NoDelay = true;
            _socket.SendTimeout = 30000;
        }
        if (_socket != null && !_case.Download) _read = ReadNative(_socket);
    }

    private void Fail(SocketFailure failure)
    {
        var error = failure.Exception ?? new IOException(failure.Message);
        Volatile.Write(ref _failure, error);
        _check.Fail(error);
    }

    private void Receive(ReceivedMessage message)
    {
        if (_expected == null) return;
        if (_case.Upload) _check.Append(message.Data);
        else if (!_case.Download && !(_case.Text ? message.Reply(message.Text) : message.Reply(message.Data)))
            throw new IOException("TCP reply rejected.");
    }

    private async Task ReadNative(Socket socket)
    {
        var buffer = new byte[BlockBytes];
        try
        {
            if (_case.Datagram)
            {
                var any = new IPEndPoint(IPAddress.Any, 0);
                while (true)
                {
                    var result = await socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, any).ConfigureAwait(false);
                    if (result.ReceivedBytes != _case.Size || !_expected!.Equals(result.RemoteEndPoint)) continue;
                    await socket.SendToAsync(buffer.AsMemory(0, result.ReceivedBytes), SocketFlags.None, result.RemoteEndPoint)
                        .ConfigureAwait(false);
                }
            }
            while (true)
            {
                int received = 0;
                do
                {
                    int count = await socket.ReceiveAsync(buffer.AsMemory(received, (_case.Text ? 64 : BlockBytes) - received),
                        SocketFlags.None).ConfigureAwait(false);
                    if (count == 0) return;
                    received += count;
                } while (_case.Text && received < 64);

                if (_case.Upload) { _check.Append(buffer.AsSpan(0, received)); continue; }
                if (_case.Text)
                {
                    if (BinaryPrimitives.ReadInt32BigEndian(buffer) != 60) throw new IOException("Invalid text frame.");
                    string text = Encoding.UTF8.GetString(buffer.AsSpan(4, 60));
                    int bytes = Encoding.UTF8.GetBytes(text, buffer.AsSpan(4));
                    BinaryPrimitives.WriteInt32BigEndian(buffer, bytes);
                    received = 4 + bytes;
                }
                int offset = 0;
                while (offset < received)
                {
                    int sent = await socket.SendAsync(buffer.AsMemory(offset, received - offset), SocketFlags.None)
                        .ConfigureAwait(false);
                    if (sent == 0) throw new EndOfStreamException();
                    offset += sent;
                }
            }
        }
        catch (Exception ex)
        {
            _check.Fail(ex);
            Volatile.Write(ref _failure, ex);
        }
    }

    internal void Phase(Control wire, bool warmup)
    {
        wire.WriteInt(Ready);
        wire.Expect(Go);
        if (_case.Upload)
        {
            _check.Wait(warmup);
            wire.WriteInt(Received);
        }
        if (_case.Download)
        {
            int end = warmup ? WarmBytes : _data.Length;
            for (int index = warmup ? 0 : WarmBytes; index < end; index += BlockBytes)
            {
                var block = _data.AsSpan(index, BlockBytes);
                if (_server == null) Write(_socket!, block);
                else
                {
                    if (_server.PendingBytes > _server.Limits.MaxPendingBytes - BlockBytes)
                        _server.WaitForSendIdleAsync(_id).WaitAsync(Deadline).GetAwaiter().GetResult();
                    if (!_server.Send(_id, block)) throw new IOException("Download rejected.");
                }
            }
            if (_server != null) _server.WaitForSendIdleAsync(_id).WaitAsync(Deadline).GetAwaiter().GetResult();
        }
        wire.Expect(Done);
        if (Volatile.Read(ref _failure) is { } error) throw error;
        wire.WriteInt(Done);
    }

    public void Dispose()
    {
        _socket?.Dispose();
        _listener?.Dispose();
        _read?.WaitAsync(Deadline).GetAwaiter().GetResult();
        _server?.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
        _node?.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
    }
}

internal sealed class TransferCheck(byte[] data)
{
    private readonly TaskCompletionSource _warm = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _offset;

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > data.Length - _offset || !bytes.SequenceEqual(data.AsSpan(_offset, bytes.Length)))
            throw new IOException($"Stream mismatch at offset {_offset}.");
        _offset += bytes.Length;
        if (_offset == WarmBytes) _warm.TrySetResult();
        if (_offset == data.Length) _done.TrySetResult();
    }

    internal void Wait(bool warmup) => (warmup ? _warm : _done).Task.WaitAsync(Deadline).GetAwaiter().GetResult();

    internal void Fail(Exception error)
    {
        _warm.TrySetException(error);
        _done.TrySetException(error);
    }
}
