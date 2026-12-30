using System.Collections.Concurrent;

namespace VelaSockets.Benchmarks;

/// <summary>Real TCP peers, one request in flight per peer. Verify each payload,
/// shutdown and restart, including every send completion and close event.</summary>
internal static class Stress
{
    private sealed class Device(int index)
    {
        internal int Index { get; } = index;
        internal long Requested { get; } = Stopwatch.GetTimestamp();
        internal readonly byte[] Buffer = new byte[128];
        internal long Sequence;
    }

    private sealed record Stats(int Cycle, int Clients, double Elapsed, double ConnectSeconds, long Replies, long Sends,
        long Allocation, long LiveHeap, long WorkingSet, int Handles, int ServerCloses, int AgentCloses,
        double SubmitSeconds, double ServerReadySeconds, double AllRepliedSeconds,
        double ConnectP50Ms, double ConnectP95Ms, double ConnectP99Ms, double ConnectMaxMs,
        double SteadySeconds, long SteadyReplies);

    internal static async Task RunAsync(int clients, int seconds, int cycles, string output,
        bool trace, bool idleStart, int backlog, int accepts)
    {
        if (clients is < 1 or > 4096 || seconds is < 1 or > 86400 || cycles is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(clients));
        await using var server = new TcpServer(Host, 0)
            { NoDelay = true, KeepAlive = true, Framing = TcpFraming.LengthPrefix };
        await using var agent = new TcpAgent
            { NoDelay = true, KeepAlive = true, Framing = TcpFraming.LengthPrefix };
        if (backlog > 0) server.SocketOptions.Backlog = backlog;
        if (accepts > 0) server.SocketOptions.AcceptConcurrency = accepts;
        var seen = new ConcurrentDictionary<long, byte>();
        var closed = new ConcurrentDictionary<long, byte>();
        var results = new List<Stats>();
        var error = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        int online = 0, quiet = 0, stopping = 0, accepted = 0, firstReplies = 0;
        var connectionTimes = new double[clients];
        long start = 0;
        double serverReady = 0, agentReady = 0, allReplied = 0;
        var allActive = NewSignal();
        long replies = 0, sends = 0;
        var allReady = NewSignal();
        var allQuiet = NewSignal();
        void Fail(string message) => error.TrySetResult(new IOException(message));
        void Fault(SocketFailure e) => Fail($"{e.Operation} {e.Kind} #{e.ConnectionId} {e.Message}");
        void Count(SendInfo e) => Interlocked.Increment(ref sends);
        void Closed(ConcurrentDictionary<long, byte> ids, CloseInfo e)
        {
            if (!ids.TryAdd(e.ConnectionId, 0) || e.Reason is not (CloseReason.PeerClosed or CloseReason.Stopped))
                Fail($"Unexpected close #{e.ConnectionId}, {e.Reason}.");
        }
        server.OnConnect += e =>
        {
            if (Interlocked.Increment(ref accepted) == clients)
                serverReady = Stopwatch.GetElapsedTime(start).TotalSeconds;
        };
        server.OnClose += e => Closed(seen, e);
        agent.OnClose += e => Closed(closed, e);
        server.OnError += Fault;
        agent.OnError += Fault;
        server.OnSend += Count;
        agent.OnSend += Count;
        server.OnReceive += m => { if (!m.Reply(m.Data)) Fail("Server reply rejected."); };
        agent.OnConnect += e =>
        {
            var device = (Device)e.Tag!;
            connectionTimes[device.Index] = Stopwatch.GetElapsedTime(device.Requested).TotalMilliseconds;
            new Random(device.Index).NextBytes(device.Buffer);
            BinaryPrimitives.WriteInt64LittleEndian(device.Buffer, device.Sequence);
            if (!idleStart && !agent.Send(e.ConnectionId, device.Buffer)) Fail("First send rejected.");
            if (Interlocked.Increment(ref online) == clients)
            {
                agentReady = Stopwatch.GetElapsedTime(start).TotalSeconds;
                allReady.TrySetResult();
            }
        };
        agent.OnReceive += m =>
        {
            var device = (Device)m.Tag!;
            if (!device.Buffer.AsSpan().SequenceEqual(m.Data))
            {
                Fail($"Device {device.Index}, sequence {device.Sequence} corrupted or reordered.");
                return;
            }
            Interlocked.Increment(ref replies);
            if (device.Sequence == 0 && Interlocked.Increment(ref firstReplies) == clients)
            {
                allReplied = Stopwatch.GetElapsedTime(start).TotalSeconds;
                allActive.TrySetResult();
            }
            if (Volatile.Read(ref stopping) != 0)
            {
                if (Interlocked.Increment(ref quiet) == clients) allQuiet.TrySetResult();
                return;
            }
            BinaryPrimitives.WriteInt64LittleEndian(device.Buffer, ++device.Sequence);
            if (!m.Reply(device.Buffer)) Fail("Agent reply rejected.");
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var process = Process.GetCurrentProcess();
        for (int cycle = 1; cycle <= cycles; cycle++)
        {
            allReady = NewSignal();
            allQuiet = NewSignal();
            allActive = NewSignal();
            online = quiet = stopping = accepted = firstReplies = 0;
            serverReady = agentReady = allReplied = 0;
            replies = sends = 0;
            server.Start();
            agent.Start();
            int port = server.GetLocalAddress()!.Port;
            start = Stopwatch.GetTimestamp();
            long before = GC.GetTotalAllocatedBytes(true);
            using var progress = trace ? new Timer(_ => Console.WriteLine(
                $"{Stopwatch.GetElapsedTime(start).TotalSeconds:F2}s agent={Volatile.Read(ref online)} server={server.ConnectionCount} " +
                $"replies={Interlocked.Read(ref replies)} workers={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount}"),
                null, 500, 1000) : null;
            for (int i = 0; i < clients; i++) agent.Connect(Host, port, tag: new Device(i), bindAddress: BindHost);
            double submitted = Stopwatch.GetElapsedTime(start).TotalSeconds;
            if (trace) Console.WriteLine($"Submitted {clients} connects in {submitted:F3}s");
            async Task Watch(Task task)
            {
                if (await Task.WhenAny(task, error.Task).ConfigureAwait(false) == error.Task) throw await error.Task;
                await task;
            }
            await Watch(allReady.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            if (idleStart)
                foreach (long id in agent.GetAllConnectionIds())
                    if (!agent.Send(id, ((Device)agent.GetExtra(id)!).Buffer)) Fail("First send rejected.");
            await Watch(allActive.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            long steadyStart = Stopwatch.GetTimestamp();
            long baseline = Interlocked.Read(ref replies);
            await Watch(Task.Delay(TimeSpan.FromSeconds(seconds)));
            long steadyReplies = Interlocked.Read(ref replies) - baseline;
            double steadySeconds = Stopwatch.GetElapsedTime(steadyStart).TotalSeconds;
            Volatile.Write(ref stopping, 1);
            await Watch(allQuiet.Task.WaitAsync(TimeSpan.FromSeconds(20)));
            double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            await agent.StopAsync().WaitAsync(Helpers.Timeout);
            await server.StopAsync().WaitAsync(Helpers.Timeout);
            if (error.Task.IsCompleted) throw await error.Task;
            if (sends != 2 * replies || accepted != clients || firstReplies != clients || steadyReplies < 1 ||
                closed.Count != cycle * clients || seen.Count != cycle * clients ||
                agent.PendingBytes != 0 || server.PendingBytes != 0 || agent.ConnectionCount != 0 || server.ConnectionCount != 0)
                throw new InvalidOperationException($"Lifecycle mismatch. tx={sends}, rx={replies}, closed={closed.Count}/{seen.Count}");
            long allocated = GC.GetTotalAllocatedBytes(true) - before;
            long heap = GC.GetTotalMemory(forceFullCollection: true);
            process.Refresh();
            Array.Sort(connectionTimes);
            double Percentile(double p) => connectionTimes[(int)((clients - 1) * p)];
            var stats = new Stats(cycle, clients, elapsed, agentReady, replies, sends, allocated, heap, process.WorkingSet64,
                process.HandleCount, seen.Count, closed.Count, submitted, serverReady, allReplied,
                Percentile(.5), Percentile(.95), Percentile(.99), connectionTimes[^1], steadySeconds, steadyReplies);
            results.Add(stats);
            Console.WriteLine(JsonSerializer.Serialize(stats));
            File.WriteAllText(output, JsonSerializer.Serialize(new
            {
                OS = RuntimeInformation.OSDescription, Framework = RuntimeInformation.FrameworkDescription,
                Address = Host, Library = LibraryVersion, IdleStart = idleStart, server.SocketOptions.Backlog, server.SocketOptions.AcceptConcurrency,
                RequestedSeconds = seconds, Cycles = cycles, Results = results
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
