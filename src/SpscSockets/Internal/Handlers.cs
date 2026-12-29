namespace SpscSockets.Internal;

// Expand multicast delegates on subscription, never on the receive/send path.
// Each dispatch sees a stable snapshot, even if a handler unsubscribes itself.
internal sealed class Handlers<T> where T : Delegate
{
    private T? _chain;
    private T[] _items = [];
    internal T[] Items => Volatile.Read(ref _items);

    internal void Add(T handler) => Update(handler, true);
    internal void Remove(T handler) => Update(handler, false);

    private void Update(T handler, bool add)
    {
        lock (this)
        {
            _chain = (T?)(add ? Delegate.Combine(_chain, handler) : Delegate.Remove(_chain, handler));
            Volatile.Write(ref _items, _chain is null ? [] : Array.ConvertAll(_chain.GetInvocationList(), d => (T)d));
        }
    }
}
