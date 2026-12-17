using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Contracts.Ipc;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Services;

public sealed class PipeWorkspaceClient : IWorkspaceClient
{
    private readonly NamedPipeClientStream _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PipeEnvelope>> _pending = new();
    private Task? _reader;
    public event Action<EngineEvent>? EventReceived;

    private readonly int _workerPid;
    public PipeWorkspaceClient(string name, int workerPid)
    {
        _workerPid = workerPid;
        _pipe = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
    public async Task ConnectAsync(string token, CancellationToken ct)
    {
        await _pipe.ConnectAsync(ct);
        var hello = new PipeEnvelope { Method = "hello", Payload = WireJson.Element(new { token }) };
        await FrameCodec.WriteAsync(_pipe, hello, ct);
        var result = await FrameCodec.ReadAsync(_pipe, ct);
        if (result?.RequestId != hello.RequestId || result.ErrorCode is not null) throw new DomainException("WorkerUnavailable", "后台握手失败。");
        _reader = ReadLoopAsync();
    }
    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            while (await FrameCodec.ReadAsync(_pipe, _lifetime.Token) is { } frame)
            {
                if (frame.Kind == "response" && _pending.TryRemove(frame.RequestId, out var completion)) completion.TrySetResult(frame);
                else if (frame.Kind == "event")
                {
                    var e = frame.Payload.Deserialize<EngineEvent>(WireJson.Options);
                    if (e is not null) EventReceived?.Invoke(e);
                }
            }
            failure = new IOException("Worker connection closed.");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidDataException)
        { failure = ex; }
        finally
        {
            foreach (var item in _pending.Values) item.TrySetException(failure ?? new IOException("Worker unavailable."));
            _pending.Clear();
            if (!_lifetime.IsCancellationRequested) EventReceived?.Invoke(new() { Type = "connection.lost", Text = "后台连接已断开，请重新启动软件。已保存数据仍在本机。" });
        }
    }
    public async Task<T> SendAsync<T>(string method, object? payload = null, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(55));
        if (method is "messages.send" or "runs.decide" or "runs.control" or "dsh.models" or "dsh.approval") AllowSetForegroundWindow(_workerPid);
        var request = new PipeEnvelope { Method = method, Payload = WireJson.Element(payload ?? new { }) };
        var completion = new TaskCompletionSource<PipeEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[request.RequestId] = completion;
        using var registration = timeout.Token.Register(() => completion.TrySetCanceled(timeout.Token));
        try
        {
            await _write.WaitAsync(timeout.Token);
            try { await FrameCodec.WriteAsync(_pipe, request, timeout.Token); }
            finally { _write.Release(); }
            var result = await completion.Task;
            if (result.ErrorCode is not null) throw new DomainException(result.ErrorCode, result.ErrorMessage ?? "操作失败。");
            return result.Payload.Deserialize<T>(WireJson.Options)!;
        }
        finally { _pending.TryRemove(request.RequestId, out _); }
    }
    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel(); await _pipe.DisposeAsync();
        if (_reader is not null) { try { await _reader; } catch (OperationCanceledException) { } }
        _lifetime.Dispose(); _write.Dispose();
    }
}
