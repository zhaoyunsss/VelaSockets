namespace VelaSockets.Internal;

internal static class FanOut
{
    internal static SendAllResult Send(Peer[] targets, Payload payload)
    {
        if (targets.Length < 2 || payload.IsBinary) return Submit(targets, payload);

        // The snapshot is immutable. No registry lock is held while encoding,
        // submitting or notifying user code. Each sender takes ownership of
        // anything still pending before the next target sees the same span.
        var owner = targets[0].Owner;
        var tcp = owner as TcpComponent;
        int size = payload.Length;
        if (size > owner.Limits.MaxPendingBytes || size > owner.Limits.MaxTotalPendingBytes ||
            (tcp != null && tcp.Framing.Mode != FrameMode.Raw && size > tcp.MaxFrameBytes) ||
            (owner is UdpServer udp && size > udp.MaxDatagramSize))
            return Submit(targets, payload);

        byte[]? array = null;
        Span<byte> bytes = size <= 512 ? stackalloc byte[size] :
            (array = ArrayPool<byte>.Shared.Rent(size)).AsSpan(0, size);
        try
        {
            payload.WriteBody(bytes, tcp?.Framing.Mode == FrameMode.Lines);
            return Submit(targets, new Payload(bytes));
        }
        finally
        {
            if (array != null) ArrayPool<byte>.Shared.Return(array);
        }
    }

    private static SendAllResult Submit(Peer[] targets, Payload payload)
    {
        int accepted = 0;
        foreach (var peer in targets)
            if (peer.Sender.Submit(payload)) accepted++;
        return new(accepted, targets.Length - accepted);
    }
}
