using System.Buffers.Binary;
using AgentWorkspace.Contracts;
using AgentWorkspace.Contracts.Ipc;
using Xunit;

namespace AgentWorkspace.UnitTests;
public sealed class FrameCodecTests
{
    [Fact] public async Task Frame_RoundTripsUnicode()
    {
        using var stream = new MemoryStream();
        await FrameCodec.WriteAsync(stream, new() { Method = "消息", Payload = WireJson.Element(new { text = "中文🙂\n换行" }) }, default);
        stream.Position = 0; var frame = await FrameCodec.ReadAsync(stream, default);
        Assert.Equal("中文🙂\n换行", frame!.Payload.GetProperty("text").GetString());
    }
    [Theory] [InlineData(-1)] [InlineData(1)] [InlineData(1048577)]
    public async Task Frame_RejectsInvalidLength(int length)
    {
        var bytes = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadAsync(new MemoryStream(bytes), default));
    }
    [Fact] public async Task Frame_RejectsTruncation()
    {
        var bytes = new byte[6]; BinaryPrimitives.WriteInt32LittleEndian(bytes, 100);
        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameCodec.ReadAsync(new MemoryStream(bytes), default));
    }
    [Fact] public async Task Frame_EndOfStreamReturnsNull() => Assert.Null(await FrameCodec.ReadAsync(new MemoryStream(), default));
}
