using System.Buffers.Binary;
using System.Text.Json;

namespace AgentWorkspace.Contracts.Ipc;

public static class FrameCodec
{
    public const int MaxFrameBytes = 1024 * 1024;
    public static async Task<PipeEnvelope?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        var first = await stream.ReadAsync(header.AsMemory(0, 1), ct);
        if (first == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), ct);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 2 or > MaxFrameBytes) throw new InvalidDataException("Invalid IPC frame length.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct);
        return JsonSerializer.Deserialize<PipeEnvelope>(bytes, WireJson.Options) ?? throw new InvalidDataException("Empty frame.");
    }

    public static async Task WriteAsync(Stream stream, PipeEnvelope envelope, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, WireJson.Options);
        if (bytes.Length > MaxFrameBytes) throw new InvalidDataException("IPC frame exceeds limit.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }
}
