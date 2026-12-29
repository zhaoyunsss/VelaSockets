namespace SpscSockets.Internal;

/// <summary>Encode text directly into the owned send buffer, once.</summary>
internal readonly ref struct Payload
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly string? _text;
    private readonly Encoding? _encoding;

    internal Payload(ReadOnlySpan<byte> data) => _data = data;
    internal Payload(string text, Encoding? encoding)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _encoding = encoding ?? Encoding.UTF8;
    }

    internal int Length => _text == null ? _data.Length : _encoding!.GetByteCount(_text);
    internal bool IsBinary => _text == null;
    internal ReadOnlySpan<byte> Bytes => _data;

    internal void Write(Span<byte> destination, FrameMode mode)
    {
        if (mode == FrameMode.LengthPrefix)
        {
            BinaryPrimitives.WriteInt32BigEndian(destination, destination.Length - 4);
            destination = destination[4..];
        }
        if (mode == FrameMode.Lines)
        {
            destination[^1] = (byte)'\n';
            destination = destination[..^1];
        }
        WriteBody(destination, mode == FrameMode.Lines);
    }

    internal void WriteBody(Span<byte> destination, bool lines)
    {
        if (lines && _encoding != null && !IsSingleByteLf(_encoding))
            throw new ArgumentException("Lines requires a single-byte LF-compatible encoding.");
        if (_text == null) _data.CopyTo(destination);
        else if (_encoding!.GetBytes(_text, destination) != destination.Length)
            throw new ArgumentException("Inconsistent encoding byte count.");

        if (lines && destination.ContainsAny((byte)'\r', (byte)'\n'))
            throw new ArgumentException("A line body cannot contain CR or LF.");
    }

    private static bool IsSingleByteLf(Encoding encoding)
    {
        if (ReferenceEquals(encoding, Encoding.UTF8)) return true;
        Span<byte> lf = stackalloc byte[1];
        return encoding.GetByteCount("\n") == 1 && encoding.GetBytes("\n", lf) == 1 && lf[0] == 10;
    }
}
