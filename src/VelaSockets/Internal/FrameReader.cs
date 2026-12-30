namespace VelaSockets.Internal;

internal sealed class FrameException(FailureKind kind, string message) : IOException(message)
{
    internal FailureKind Kind => kind;
}

/// <summary>Linear scan. Only a partial frame can cause compaction or growth.</summary>
internal sealed class FrameReader : IDisposable
{
    private readonly TcpFraming _framing;
    private readonly int _maxBody, _readSize;
    private byte[] _array;
    private int _start, _end, _scanned;

    internal FrameReader(TcpComponent options)
    {
        _framing = options.Framing;
        _maxBody = options.MaxFrameBytes;
        _readSize = options.ReadBufferSize;
        _array = ArrayPool<byte>.Shared.Rent(_readSize);
    }

    internal bool HasBytes => _end != _start;

    internal Memory<byte> Writable()
    {
        if (_start == _end) _start = _end = 0;
        if (_end == _array.Length)
        {
            if (_start != 0)
            {
                _array.AsSpan(_start, _end - _start).CopyTo(_array);
                _end -= _start;
                _start = 0;
            }
            else
            {
                int next = (int)Math.Min((long)_array.Length * 2, _maxBody + 4L);
                if (next <= _end) throw TooLarge();
                var larger = ArrayPool<byte>.Shared.Rent(next);
                _array.AsSpan().CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_array);
                _array = larger;
            }
        }
        return _array.AsMemory(_end, Math.Min(_readSize, _array.Length - _end));
    }

    internal void Advance(int count) => _end += count;

    internal bool TryRead(out ReadOnlyMemory<byte> result)
    {
        result = default;
        int length = _end - _start;
        if (length == 0) return false;
        int offset = 0, body = length, consumed = length;

        switch (_framing.Mode)
        {
            case FrameMode.LengthPrefix:
                if (length < 4) return false;
                body = BinaryPrimitives.ReadInt32BigEndian(_array.AsSpan(_start, 4));
                if ((uint)body > (uint)_maxBody) throw TooLarge();
                offset = 4;
                consumed = 4 + body;
                if (length < consumed) return false;
                break;
            case FrameMode.FixedSize:
                if (length < _framing.Size) return false;
                body = consumed = _framing.Size;
                break;
            case FrameMode.Lines:
                int next = _array.AsSpan(_start + _scanned, length - _scanned).IndexOf((byte)'\n');
                if (next < 0)
                {
                    // One extra byte is possible while waiting for the LF of CRLF.
                    if (length > _maxBody && (length != _maxBody + 1 || _array[_end - 1] != '\r'))
                        throw TooLarge();
                    _scanned = length;
                    return false;
                }
                body = _scanned + next;
                consumed = body + 1;
                if (body > 0 && _array[_start + body - 1] == '\r') body--;
                if (body > _maxBody) throw TooLarge();
                _scanned = 0;
                break;
        }
        result = _array.AsMemory(_start + offset, body);
        _start += consumed;
        return true;
    }

    private static FrameException TooLarge() => new(FailureKind.TooLarge, "TCP frame exceeds MaxFrameBytes.");
    public void Dispose() => ArrayPool<byte>.Shared.Return(_array);
}
