namespace AgentWorkspace.Application;

/// <summary>Assigns both slots together, in arrival order among candidates whose agent is free.</summary>
internal sealed class ExecutionSlots(int capacity)
{
    private readonly object _sync = new();
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly LinkedList<Waiter> _waiting = new();

    public ValueTask<IDisposable> AcquireAsync(string agentId, CancellationToken token)
    {
        LinkedListNode<Waiter> node;
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            if (_waiting.Count == 0 && _running.Count < capacity && _running.Add(agentId))
                return new(new Lease(this, agentId));
            node = _waiting.AddLast(new Waiter(agentId, token));
            FillAvailableSlots();
        }
        return AwaitLeaseAsync(node, token);
    }

    private async ValueTask<IDisposable> AwaitLeaseAsync(LinkedListNode<Waiter> node, CancellationToken token)
    {
        using var registration = token.Register(() =>
        {
            lock (_sync)
            {
                if (node.List is null) return;
                _waiting.Remove(node);
                node.Value.Lease.TrySetCanceled(token);
            }
        });
        return await node.Value.Lease.Task.ConfigureAwait(false);
    }

    private void Release(string agentId)
    {
        lock (_sync)
        {
            _running.Remove(agentId);
            FillAvailableSlots();
        }
    }

    private void FillAvailableSlots()
    {
        for (var node = _waiting.First; node is not null && _running.Count < capacity;)
        {
            var candidate = node;
            node = node.Next;
            var waiter = candidate.Value;
            if (waiter.Token.IsCancellationRequested)
            {
                _waiting.Remove(candidate);
                waiter.Lease.TrySetCanceled(waiter.Token);
            }
            else if (_running.Add(waiter.AgentId))
            {
                _waiting.Remove(candidate);
                waiter.Lease.TrySetResult(new Lease(this, waiter.AgentId));
            }
        }
    }

    private sealed record Waiter(string AgentId, CancellationToken Token)
    {
        public TaskCompletionSource<IDisposable> Lease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lease(ExecutionSlots owner, string agentId) : IDisposable
    {
        private ExecutionSlots? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(agentId);
    }
}
