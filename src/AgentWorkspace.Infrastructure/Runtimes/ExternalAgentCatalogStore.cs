using System.Text.Json;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Infrastructure.Runtimes;

public sealed class ExternalAgentCatalogStore(
    string dataRoot, Func<CancellationToken, Task<ExternalAgentProbe[]>> detect, CancellationToken lifetime)
{
    public const string FileName = "external-agent-catalog.json";
    private readonly string _path = Path.Combine(dataRoot, FileName);
    private readonly object _gate = new();
    // Disk snapshots may come from another device. Only trust this worker's probes.
    private ExternalAgentCatalogStatus _state = new(null);
    private bool _initializationRequested;

    public ExternalAgentCatalogStatus Current
    {
        get { lock (_gate) return _state; }
    }

    public ExternalAgentCatalogStatus Start(bool force)
    {
        lock (_gate)
        {
            if (_state.IsRefreshing || (!force && (_state.Catalog is not null || _initializationRequested)))
                return _state;

            _initializationRequested = true;
            _state = _state with { IsRefreshing = true, RefreshFailed = false };
            _ = Task.Run(RefreshAsync);
            return _state;
        }
    }

    private async Task RefreshAsync()
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var engines = await detect(lifetime);
            lifetime.ThrowIfCancellationRequested();
            var catalog = new ExternalAgentCatalog(DateTimeOffset.UtcNow, engines.Select(e => e with
            {
                Models = (e.Models ?? []).Where(m => !string.IsNullOrWhiteSpace(m) && m.Length <= 128)
                    .Distinct(StringComparer.Ordinal).Take(256).ToArray(),
                Entries = (e.Entries ?? [])
                    .Where(item => !string.IsNullOrWhiteSpace(item.SourceId) && item.SourceId.Length <= 128 &&
                                   !string.IsNullOrWhiteSpace(item.ModelId) && item.ModelId.Length <= 128)
                    .Take(256)
                    .ToArray()
            }).ToArray());
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(catalog, WireJson.Options), lifetime);
            File.Move(temp, _path, overwrite: true);
            lock (_gate) _state = new(catalog);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (_gate) _state = _state with { IsRefreshing = false, RefreshFailed = true };
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
