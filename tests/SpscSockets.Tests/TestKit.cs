global using System.Net;
global using System.Net.Sockets;
global using System.Text;
global using System.Buffers.Binary;
global using System.Threading.Channels;
global using static SpscSockets.Tests.TestKit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace SpscSockets.Tests;

internal static class TestKit
{
    internal const string Loop = "127.0.0.1";
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(6);
    internal static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static Task<T> Next<T>(this Channel<T> channel) => channel.Reader.ReadAsync().AsTask().WaitAsync(Limit);
    internal static Channel<T> Queue<T>() => Channel.CreateUnbounded<T>();
    internal static Socket Tcp(AddressFamily family = AddressFamily.InterNetwork) =>
        new(family, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
    internal static Socket Udp(AddressFamily family = AddressFamily.InterNetwork) =>
        new(family, SocketType.Dgram, ProtocolType.Udp);

    internal static async Task<Socket> Join(TcpServer server)
    {
        var socket = Tcp(server.GetLocalAddress()!.AddressFamily);
        await socket.ConnectAsync(server.GetLocalAddress()!).WaitAsync(Limit);
        return socket;
    }

    internal static async Task Write(this Socket socket, ReadOnlyMemory<byte> data)
    {
        while (!data.IsEmpty)
        {
            int count = await socket.SendAsync(data, SocketFlags.None).AsTask().WaitAsync(Limit);
            Assert.True(count > 0);
            data = data[count..];
        }
    }

    internal static async Task<byte[]> Read(this Socket socket, int length)
    {
        byte[] data = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int count = await socket.ReceiveAsync(data.AsMemory(offset), SocketFlags.None).AsTask().WaitAsync(Limit);
            Assert.True(count > 0, $"Unexpected EOF after {offset}/{length} bytes.");
            offset += count;
        }
        return data;
    }

    internal static async Task Eventually(Func<bool> test)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!test()) await Task.Delay(5, timeout.Token);
    }

    internal static byte[] Frame(params byte[][] bodies)
    {
        using var output = new MemoryStream();
        Span<byte> header = stackalloc byte[4];
        foreach (var body in bodies)
        {
            BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
            output.Write(header);
            output.Write(body);
        }
        return output.ToArray();
    }
}
