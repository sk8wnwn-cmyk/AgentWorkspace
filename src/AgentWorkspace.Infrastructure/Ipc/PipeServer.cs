using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using AgentWorkspace.Contracts;
using AgentWorkspace.Contracts.Ipc;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Ipc;

public sealed class PipeServer(string pipeName, string token,
    Func<string, System.Text.Json.JsonElement, string, CancellationToken, Task<object>> handler,
    Func<string, bool>? canRunConcurrently = null,
    int maxConcurrentBackgroundRequests = 4)
{
    private readonly Func<string, bool> _canRunConcurrently = canRunConcurrently ?? (static method => method == "providers.test");
    private readonly int _maxConcurrentBackgroundRequests = Math.Clamp(maxConcurrentBackgroundRequests, 1, 16);
    private Channel<PipeEnvelope>? _output;
    public void Publish(EngineEvent e) => _output?.Writer.TryWrite(new() { Kind = "event", Method = e.Type, Payload = WireJson.Element(e) });

    private async Task<PipeEnvelope> ExecuteRequestAsync(PipeEnvelope request, CancellationToken ct)
    {
        try
        {
            if (request.ProtocolVersion != 1) throw new DomainException("ProtocolMismatch", "客户端与后台协议不一致，请重启或更新软件。");
            var result = await handler(request.Method, request.Payload, request.RequestId, ct);
            return new() { Kind = "response", RequestId = request.RequestId, Payload = WireJson.Element(result) };
        }
        catch (Exception ex)
        {
            var code = ex is DomainException domain ? domain.Code : ex is OperationCanceledException ? "Cancelled" : "OperationFailed";
            var message = ex is DomainException ? ex.Message : ex is OperationCanceledException ? "操作已取消或超时。" : "操作未完成，请检查配置与本机日志。";
            Serilog.Log.Warning("Request {Method} failed with {Code}; no request payload logged", request.Method, code);
            return new() { Kind = "response", RequestId = request.RequestId, Payload = WireJson.Element<object?>(null), ErrorCode = code, ErrorMessage = message };
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(ct);
            if (!IsLocalClient(pipe)) continue;
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshake.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var hello = await FrameCodec.ReadAsync(pipe, handshake.Token);
                if (hello?.Method != "hello" || hello.ProtocolVersion != 1 ||
                    !hello.Payload.TryGetProperty("token", out var supplied) || !TokenEquals(supplied.GetString(), token)) continue;
                await FrameCodec.WriteAsync(pipe, new() { Kind = "response", RequestId = hello.RequestId, Payload = WireJson.Element(new { ready = true, protocolVersion = 1 }) }, ct);
                var output = Channel.CreateBounded<PipeEnvelope>(new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });
                _output = output;
                using var bgExecSlots = new SemaphoreSlim(_maxConcurrentBackgroundRequests, _maxConcurrentBackgroundRequests);
                using var bgQueueSlots = new SemaphoreSlim(_maxConcurrentBackgroundRequests * 2, _maxConcurrentBackgroundRequests * 2);
                var backgroundTasks = new ConcurrentDictionary<Task, byte>();
                var writeTask = Task.Run(async () =>
                {
                    await foreach (var envelope in output.Reader.ReadAllAsync(session.Token))
                        await FrameCodec.WriteAsync(pipe, envelope, session.Token);
                }, session.Token);
                try
                {
                    while (await FrameCodec.ReadAsync(pipe, session.Token) is { } request)
                    {
                        if (request.Kind != "request") continue;
                        if (_canRunConcurrently(request.Method))
                        {
                            await bgQueueSlots.WaitAsync(session.Token);
                            var bgTask = Task.Run(async () =>
                            {
                                try
                                {
                                    await bgExecSlots.WaitAsync(session.Token);
                                    try
                                    {
                                        var response = await ExecuteRequestAsync(request, session.Token);
                                        await output.Writer.WriteAsync(response, session.Token);
                                    }
                                    finally { bgExecSlots.Release(); }
                                }
                                catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException or ObjectDisposedException) { }
                                finally { bgQueueSlots.Release(); }
                            });
                            backgroundTasks[bgTask] = 0;
                            _ = bgTask.ContinueWith(done => backgroundTasks.TryRemove(done, out _),
                                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                            continue;
                        }
                        var inlineResponse = await ExecuteRequestAsync(request, session.Token);
                        await output.Writer.WriteAsync(inlineResponse, session.Token);
                    }
                }
                finally
                {
                    _output = null;
                    session.Cancel();
                    try { await Task.WhenAll(backgroundTasks.Keys); } catch { }
                    output.Writer.TryComplete();
                    try { await writeTask; } catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or System.Text.Json.JsonException)
            {
                if (ct.IsCancellationRequested) return;
                Serilog.Log.Information("IPC session ended: {Type}", ex.GetType().Name);
            }
        }
    }
    private static bool TokenEquals(string? a, string b) => a is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    private static bool IsLocalClient(NamedPipeServerStream stream)
    {
        var name = new StringBuilder(256);
        var success = GetNamedPipeClientComputerName(stream.SafePipeHandle, name, (uint)name.Capacity);
        var error = Marshal.GetLastWin32Error();
        // Win32 reports ERROR_PIPE_LOCAL (229) rather than a computer name for a local pipe.
        var accepted = !success && error == 229 || success &&
            (name.ToString() == "." || string.Equals(name.ToString().TrimStart('\\'), Environment.MachineName, StringComparison.OrdinalIgnoreCase));
        if (!accepted) Serilog.Log.Warning("Local IPC check rejected client: success={Success}, machine={Machine}, error={Error}", success, name.ToString(), error);
        return accepted;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientComputerName(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, StringBuilder computerName, uint length);
}
