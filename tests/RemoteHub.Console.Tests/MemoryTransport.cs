using System.Threading.Channels;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Tests;

/// <summary>In-memory IMessageTransport pair: what one side sends the other receives.</summary>
public sealed class MemoryTransport : IMessageTransport
{
    public string? CloseReason { get; set; }
    private readonly ChannelWriter<byte[]> _out;
    private readonly ChannelReader<byte[]> _in;

    private MemoryTransport(ChannelWriter<byte[]> o, ChannelReader<byte[]> i) { _out = o; _in = i; }

    public static (MemoryTransport A, MemoryTransport B) CreatePair()
    {
        var ab = Channel.CreateUnbounded<byte[]>();
        var ba = Channel.CreateUnbounded<byte[]>();
        return (new MemoryTransport(ab.Writer, ba.Reader), new MemoryTransport(ba.Writer, ab.Reader));
    }

    public Task SendAsync(byte[] message, CancellationToken ct)
    {
        if (!_out.TryWrite(message)) throw new IOException("closed");
        return Task.CompletedTask;
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken ct)
    {
        try { return await _in.ReadAsync(ct); }
        catch (ChannelClosedException) { return null!; }
    }

    public Task CloseAsync(CancellationToken ct) { _out.TryComplete(); return Task.CompletedTask; }
    public void Dispose() => _out.TryComplete();
}
