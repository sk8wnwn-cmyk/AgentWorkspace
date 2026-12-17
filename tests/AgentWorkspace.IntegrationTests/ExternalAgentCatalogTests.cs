using AgentWorkspace.Contracts;
using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class ExternalAgentCatalogTests
{
    [Fact]
    public async Task StartupReprobesOnEachDeviceAndRefreshIsExplicitWithinProcess()
    {
        await using var workspace = new EngineFixture();
        var probes = 0;
        var models = Array.Empty<ExternalAgentProbe>();
        Task<ExternalAgentProbe[]> Detect(CancellationToken _)
        {
            Interlocked.Increment(ref probes);
            return Task.FromResult(models);
        }

        var first = new ExternalAgentCatalogStore(workspace.DirectoryPath, Detect, CancellationToken.None);
        Assert.Null(first.Current.Catalog);
        Assert.True(first.Start(force: false).IsRefreshing);
        Assert.Empty((await WaitForRefreshAsync(first)).Catalog!.Engines);
        Assert.Equal(1, probes);

        models = [new("codex", ExternalAgentAvailability.Available, ["new-local-model"])];
        var reopened = new ExternalAgentCatalogStore(workspace.DirectoryPath, Detect, CancellationToken.None);
        Assert.Null(reopened.Current.Catalog);
        Assert.True(reopened.Start(force: false).IsRefreshing);
        var updated = (await WaitForRefreshAsync(reopened)).Catalog!;
        Assert.Equal(new[] { "new-local-model" }, Assert.Single(updated.Engines).Models);
        Assert.False(reopened.Start(force: false).IsRefreshing);
        Assert.Equal(2, probes);

        models = [new("claude", ExternalAgentAvailability.CliDetected)];
        var nextStartup = new ExternalAgentCatalogStore(workspace.DirectoryPath, Detect, CancellationToken.None);
        Assert.Null(nextStartup.Start(force: false).Catalog);
        Assert.Equal("claude", Assert.Single((await WaitForRefreshAsync(nextStartup)).Catalog!.Engines).Engine);
        Assert.Equal(3, probes);
    }

    [Fact]
    public async Task ConcurrentRefreshCoalescesAndFailureKeepsLastSavedCatalog()
    {
        await using var workspace = new EngineFixture();
        var firstProbe = Task.FromResult<ExternalAgentProbe[]>([new("dsh", ExternalAgentAvailability.Available, ["vendor/model"])]);
        var pending = new TaskCompletionSource<ExternalAgentProbe[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int probes = 0;
        Task<ExternalAgentProbe[]> Detect(CancellationToken _) =>
            Interlocked.Increment(ref probes) == 1 ? firstProbe : pending.Task;
        var cache = new ExternalAgentCatalogStore(workspace.DirectoryPath, Detect, CancellationToken.None);

        cache.Start(force: false);
        var saved = (await WaitForRefreshAsync(cache)).Catalog!;
        Assert.True(cache.Start(force: true).IsRefreshing);
        Assert.True(cache.Start(force: true).IsRefreshing);
        Assert.Same(saved, cache.Current.Catalog);
        pending.SetException(new IOException("Isolated probe failure"));

        var failed = await WaitForRefreshAsync(cache);
        Assert.True(failed.RefreshFailed);
        Assert.Same(saved, failed.Catalog);
        Assert.Equal(2, probes);
        var reopened = new ExternalAgentCatalogStore(workspace.DirectoryPath, Detect, CancellationToken.None);
        Assert.Null(reopened.Start(force: false).Catalog);
        Assert.True((await WaitForRefreshAsync(reopened)).RefreshFailed);
        Assert.Null(reopened.Current.Catalog);
        Assert.Equal(3, probes);
    }

    private static async Task<ExternalAgentCatalogStatus> WaitForRefreshAsync(ExternalAgentCatalogStore store)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var status = store.Current;
        while (status.IsRefreshing)
        {
            await Task.Delay(20, timeout.Token);
            status = store.Current;
        }
        return status;
    }
}
