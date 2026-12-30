namespace VelaSockets.Internal;

internal sealed partial class SendQueue
{
    // Only an already-busy, deadline-free TCP writer may combine messages.
    // The producer can append to the last block under _gate up to the instant
    // TryNext takes it. Nothing waits for a second message to arrive.
    private const int MaxBlockMessages = 16;
    private const int MaxBlockBytes = 128 * 1024;
    private readonly record struct Receipt(long RequestId, int BodyLength, int End);
    private Item _tail;

    private static int BlockSize(int length, int maxPending)
    {
        if (length >= MaxBlockBytes) return length;
        int wanted = Math.Clamp(length * 8, 256, MaxBlockBytes);
        return Math.Min(wanted, maxPending);
    }

    private bool TryAppend(Payload payload, int size, int length)
    {
        if (_tail.Buffer is null || _tail.Count == MaxBlockMessages ||
            length > Math.Min(_tail.Buffer.Length, MaxBlockBytes) - _tail.Length)
            return false;

        // Encode into the final location. If validation throws, the previous
        // boundary is unchanged and no part of the failed request is sent.
        payload.Write(_tail.Buffer.AsSpan(_tail.Length, length), _framing.Mode);
        var receipts = _tail.Receipts;
        if (receipts is null)
        {
            receipts = ArrayPool<Receipt>.Shared.Rent(MaxBlockMessages);
            receipts[0] = new(_tail.RequestId, _tail.BodyLength, _tail.Length);
        }
        int end = _tail.Length + length;
        receipts[_tail.Count] = new(_owner.NextRequest(), size, end);
        _tail = _tail with { Length = end, Receipts = receipts, Count = _tail.Count + 1 };
        return true;
    }

    // One logical completion per send, even across a partially written block.
    private void CompleteBlock(Item block, int written, Exception? failure, bool canceled)
    {
        var receipts = block.Receipts!;
        try
        {
            for (int i = 0; i < block.Count; i++)
            {
                var message = receipts[i];
                if (message.End <= written)
                    _owner.Sent(_peer, message.RequestId, message.BodyLength, block.Remote);
                else
                {
                    NotifyFailure(message.RequestId, block.Remote, failure, canceled);
                    canceled = true;
                    failure = null;
                }
            }
        }
        finally { ArrayPool<Receipt>.Shared.Return(receipts); }
    }
}
