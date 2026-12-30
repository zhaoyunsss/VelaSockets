using VelaSockets.Internal;

namespace VelaSockets.Tests;

// Exercise scatter, coalescing and array-pool growth independently of how the
// host TCP stack happens to split writes on a given test run.
public sealed class FramingPropertyTests
{
    [Theory]
    [InlineData(FrameMode.Lines, 1)]
    [InlineData(FrameMode.Lines, 33)]
    [InlineData(FrameMode.Lines, 4096)]
    [InlineData(FrameMode.FixedSize, 1)]
    [InlineData(FrameMode.FixedSize, 31)]
    [InlineData(FrameMode.LengthPrefix, 2)]
    [InlineData(FrameMode.LengthPrefix, 81)]
    [InlineData(FrameMode.LengthPrefix, 8192)]
    public void RandomFragmentationPreservesEveryFrame(FrameMode mode, int readSize)
    {
        var random = new Random(772);
        using var options = new TcpServer
        {
            ReadBufferSize = readSize,
            MaxFrameBytes = 8192,
            Framing = mode switch
            {
                FrameMode.Lines => TcpFraming.Lines,
                FrameMode.FixedSize => TcpFraming.FixedSize(37),
                _ => TcpFraming.LengthPrefix
            }
        };
        using var reader = new FrameReader(options);
        using var input = new MemoryStream();
        List<byte[]> expected = [];
        var header = new byte[4];
        for (int i = 0; i < 512; i++)
        {
            int size = mode == FrameMode.FixedSize ? 37 : i % 29 == 0 ? 8192 : i % 17 == 0 ? 0 : random.Next(1, 400);
            byte[] frame = new byte[size];
            random.NextBytes(frame);
            if (mode == FrameMode.Lines)
            {
                for (int j = 0; j < frame.Length; j++)
                    frame[j] = (byte)('a' + frame[j] % 26);
            }
            if (mode == FrameMode.LengthPrefix)
            {
                BinaryPrimitives.WriteInt32BigEndian(header, frame.Length);
                input.Write(header);
            }
            input.Write(frame);
            if (mode == FrameMode.Lines) input.Write(i % 2 == 0 ? "\r\n"u8 : "\n"u8);
            expected.Add(frame);
        }
        var wire = input.ToArray().AsSpan();
        int delivered = 0;
        while (!wire.IsEmpty)
        {
            var output = reader.Writable().Span;
            int count = random.Next(1, Math.Min(output.Length, wire.Length) + 1);
            wire[..count].CopyTo(output);
            wire = wire[count..];
            reader.Advance(count);
            while (reader.TryRead(out var body))
            {
                Assert.True(body.Span.SequenceEqual(expected[delivered]), $"Frame {delivered} changed.");
                delivered++;
            }
        }
        Assert.False(reader.HasBytes);
        Assert.Equal(expected.Count, delivered);
    }

    [Theory]
    [InlineData(0x80000000u)]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(1025u)]
    public void HostileLengthIsRejectedBeforeReadingBody(uint length)
    {
        using var options = new TcpServer { Framing = TcpFraming.LengthPrefix, MaxFrameBytes = 1024 };
        using var reader = new FrameReader(options);
        BinaryPrimitives.WriteUInt32BigEndian(reader.Writable().Span, length);
        reader.Advance(4);
        var error = Assert.Throws<FrameException>(() => reader.TryRead(out _));
        Assert.Equal(FailureKind.TooLarge, error.Kind);
    }
}
