namespace VelaSockets.Internal;

internal static class Endpoints
{
    internal static IPAddress BindIp(string? address, AddressFamily family = AddressFamily.InterNetwork)
        => string.IsNullOrWhiteSpace(address) || address == "*" ? Any(family) : IPAddress.Parse(address);

    internal static IPAddress Any(AddressFamily family) =>
        family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;

    internal static int CheckPort(int port, bool allowZero = false)
    {
        if (port < (allowZero ? 0 : 1) || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        return port;
    }

    [return: NotNullIfNotNull(nameof(ep))]
    internal static IPEndPoint? Copy(IPEndPoint? ep) =>
        ep is null ? null : new IPEndPoint(CopyAddress(ep.Address), ep.Port);

    // Both IPv6 ScopeId and the legacy IPv4 Address setter mutate IPAddress.
    // A shallow endpoint copy can corrupt a session key or change a queued reply.
    [return: NotNullIfNotNull(nameof(address))]
    internal static IPAddress? CopyAddress(IPAddress? address)
    {
        if (address is null) return null;
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out int length)) throw new InvalidOperationException("Invalid IP address.");
        return length == 4 ? new IPAddress(bytes[..4]) : new IPAddress(bytes, address.ScopeId);
    }

    internal static bool IsMulticast(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return address.IsIPv6Multicast;
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out _) && bytes[0] is >= 224 and <= 239;
    }

    internal static int Milliseconds(TimeSpan timeout) => (int)Math.Ceiling(timeout.TotalMilliseconds);
}
