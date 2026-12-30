namespace VelaSockets.Internal;

internal static class SocketFactory
{
    // Linux UAPI values. The .NET SocketOptionName mapping is not 1:1 for
    // SO_REUSEADDR and exposes neither multicast-all option.
    private const int LinuxSocket = 1, LinuxReuseAddress = 2, LinuxReusePort = 15;
    private const int LinuxIp = 0, LinuxMulticastAll = 49;
    private const int LinuxIpv6 = 41, LinuxIpv6MulticastAll = 29;

    internal static Socket Create(SocketComponent owner, AddressFamily family, bool tcp, bool dual = false)
    {
        if (dual && family != AddressFamily.InterNetworkV6)
            throw new ArgumentException("DualMode requires the IPv6 wildcard address (::).");
        var socket = new Socket(family, tcp ? SocketType.Stream : SocketType.Dgram,
            tcp ? ProtocolType.Tcp : ProtocolType.Udp);
        try
        {
            if (family == AddressFamily.InterNetworkV6) socket.DualMode = dual;
            if (owner.ReuseAddressPolicy == ReuseAddressPolicy.ReuseAddress)
            {
                // .NET's Unix PAL toggles SO_REUSEPORT as well as SO_REUSEADDR.
                // Keep address sharing independent from Linux load distribution.
                if (OperatingSystem.IsLinux()) socket.SetRawSocketOption(LinuxSocket, LinuxReuseAddress, BitConverter.GetBytes(1));
                else socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            else if (OperatingSystem.IsWindows()) socket.ExclusiveAddressUse = true;

            if (owner.PortSharing)
            {
                if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("SO_REUSEPORT requires Linux.");
                if (owner is not (TcpServer or UdpServer or UdpNode))
                    throw new InvalidOperationException("ReusePort is for TCP/UDP listeners.");
                // Linux asm-generic SOL_SOCKET=1, SO_REUSEPORT=15. Do not use
                // ReuseUnicastPort, which has different semantics on Windows.
                socket.SetRawSocketOption(LinuxSocket, LinuxReusePort, BitConverter.GetBytes(1));
            }

            if (!tcp && OperatingSystem.IsLinux() &&
                owner is not (UdpCastComponent { SendOnly: true } or UdpClient { SendOnly: true }))
                RestrictMulticast(socket, dual);

            ApplyBuffers(owner, socket);
            if (tcp && owner is not TcpServer) ApplyTcp((TcpComponent)owner, socket);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private static void RestrictMulticast(Socket socket, bool dual)
    {
        // Linux normally delivers traffic for groups joined by OTHER sockets,
        // even to an unrelated unicast-only UDP server on the same port.
        ReadOnlySpan<byte> off = [0, 0, 0, 0];
        bool ipv6 = socket.AddressFamily == AddressFamily.InterNetworkV6;
        string name = "IP_MULTICAST_ALL";
        try
        {
            if (!ipv6 || dual) socket.SetRawSocketOption(LinuxIp, LinuxMulticastAll, off);
            name = "IPV6_MULTICAST_ALL";
            if (ipv6) socket.SetRawSocketOption(LinuxIpv6, LinuxIpv6MulticastAll, off);
        }
        catch (SocketException ex)
        {
            ex.Data["SocketOption"] = name;
            throw;
        }
    }

    internal static void ApplyBuffers(SocketComponent owner, Socket socket)
    {
        if (owner.SocketOptions.ReceiveBufferSize is int receive) socket.ReceiveBufferSize = receive;
        if (owner.SocketOptions.SendBufferSize is int send) socket.SendBufferSize = send;
    }

    internal static void ApplyTcp(TcpComponent owner, Socket socket)
    {
        socket.NoDelay = owner.NoDelay;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, owner.KeepAlive);
        if (!owner.KeepAlive) return;
        if (owner.KeepAliveTime is { } time) SetTcp(socket, SocketOptionName.TcpKeepAliveTime, (int)time.TotalSeconds);
        if (owner.KeepAliveInterval is { } interval) SetTcp(socket, SocketOptionName.TcpKeepAliveInterval, (int)interval.TotalSeconds);
        if (owner.KeepAliveRetryCount is int count) SetTcp(socket, SocketOptionName.TcpKeepAliveRetryCount, count);
    }

    private static void SetTcp(Socket socket, SocketOptionName name, int value)
    {
        try { socket.SetSocketOption(SocketOptionLevel.Tcp, name, value); }
        catch (SocketException ex) { ex.Data["SocketOption"] = name.ToString(); throw; }
    }

    internal static SocketOptionsInfo? Inspect(Socket socket)
    {
        try { return ReadOptions(socket); }
        catch (ObjectDisposedException) { return null; }
    }

    private static SocketOptionsInfo ReadOptions(Socket socket)
    {
        bool tcp = socket.SocketType == SocketType.Stream;
        bool? portSharing = null;
        bool reuseAddress;
        if (OperatingSystem.IsLinux())
        {
            Span<byte> bytes = stackalloc byte[4];
            socket.GetRawSocketOption(LinuxSocket, LinuxReuseAddress, bytes);
            reuseAddress = BitConverter.ToInt32(bytes) != 0;
            socket.GetRawSocketOption(LinuxSocket, LinuxReusePort, bytes);
            portSharing = BitConverter.ToInt32(bytes) != 0;
        }
        else reuseAddress = Get(socket, SocketOptionLevel.Socket, SocketOptionName.ReuseAddress) == 1;
        return new(socket.ReceiveBufferSize, socket.SendBufferSize,
            reuseAddress,
            socket.AddressFamily == AddressFamily.InterNetworkV6 && socket.DualMode,
            tcp ? socket.NoDelay : null,
            tcp ? Get(socket, SocketOptionLevel.Socket, SocketOptionName.KeepAlive) == 1 : null,
            tcp ? Seconds(socket, SocketOptionName.TcpKeepAliveTime) : null,
            tcp ? Seconds(socket, SocketOptionName.TcpKeepAliveInterval) : null,
            tcp ? Get(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount) : null,
            portSharing);
    }

    private static TimeSpan? Seconds(Socket socket, SocketOptionName name) =>
        Get(socket, SocketOptionLevel.Tcp, name) is int seconds ? TimeSpan.FromSeconds(seconds) : null;

    private static int? Get(Socket socket, SocketOptionLevel level, SocketOptionName name)
    {
        try { return (int)socket.GetSocketOption(level, name)!; }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException) { return null; }
    }
}
