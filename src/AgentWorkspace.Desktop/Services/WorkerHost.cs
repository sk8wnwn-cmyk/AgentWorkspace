using System.Diagnostics;
using System.Security.Cryptography;

namespace AgentWorkspace.Desktop.Services;

public sealed class WorkerHost(string dataRoot, bool demoWorkspace = false) : IAsyncDisposable
{
    private Process? _process;
    public PipeWorkspaceClient? Client { get; private set; }
    public async Task StartAsync(CancellationToken ct)
    {
        var pipe = "AgentWorkspace-" + Guid.NewGuid().ToString("N");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var worker = Path.Combine(AppContext.BaseDirectory, "AgentWorkspace.Worker.exe");
        var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, WorkingDirectory = AppContext.BaseDirectory };
        if (File.Exists(worker)) start.FileName = worker;
        else
        {
            var root = FindProjectRoot();
            var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var dll = Path.Combine(root, $"src/AgentWorkspace.Worker/bin/{config}/net10.0-windows/AgentWorkspace.Worker.dll");
            if (!File.Exists(dll)) throw new FileNotFoundException("后台程序缺失，请重新安装完整发布包。");
            var localDotnet = Path.Combine(root, ".tools/dotnet/dotnet.exe");
            start.FileName = File.Exists(localDotnet) ? localDotnet : "dotnet";
            start.ArgumentList.Add(dll);
        }
        foreach (var arg in new[] { "--pipe", pipe, "--data", dataRoot, "--parent", Environment.ProcessId.ToString() }) start.ArgumentList.Add(arg);
        if (demoWorkspace) start.ArgumentList.Add("--demo-workspace");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        _process = Process.Start(start) ?? throw new IOException("无法启动后台程序。");
        await _process.StandardInput.WriteLineAsync(token);
        _process.StandardInput.Close();
        Client = new(pipe, _process.Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await Client.ConnectAsync(token, timeout.Token);
    }
    private static string FindProjectRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "AgentWorkspace.sln"))) return current.FullName;
        throw new FileNotFoundException("找不到后台程序。请使用完整安装包。");
    }
    public async ValueTask DisposeAsync()
    {
        if (Client is not null)
        {
            try { using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await Client.SendAsync<bool>("worker.shutdown", ct: stop.Token); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { }
            await Client.DisposeAsync();
        }
        if (_process is not null)
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException) { if (!_process.HasExited) _process.Kill(true); }
            finally { _process.Dispose(); }
        }
    }
}
