namespace DownloadManager.Engine;

/// <summary>Async gate limiting how many downloads run at once; the limit can change at runtime.</summary>
internal sealed class ConcurrencyGate(int limit)
{
    private sealed class Waiter
    {
        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration;
    }

    private readonly object _lock = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private int _limit = Math.Max(1, limit);
    private int _active;

    public Task WaitAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled(ct);

        lock (_lock)
        {
            if (_active < _limit && _waiters.Count == 0)
            {
                _active++;
                return Task.CompletedTask;
            }

            var waiter = new Waiter();
            var node = _waiters.AddLast(waiter);
            if (ct.CanBeCanceled)
            {
                waiter.Registration = ct.Register(() =>
                {
                    lock (_lock)
                    {
                        if (node.List is null) return;       // already granted
                        _waiters.Remove(node);
                        waiter.Tcs.TrySetCanceled(ct);
                    }
                });
            }
            return waiter.Tcs.Task;
        }
    }

    public void Release()
    {
        lock (_lock)
        {
            if (_active <= 0) throw new InvalidOperationException("ConcurrencyGate.Release called without a matching WaitAsync.");
            _active--;
            Pump();
        }
    }

    public void SetLimit(int newLimit)
    {
        lock (_lock)
        {
            _limit = Math.Max(1, newLimit);
            Pump();
        }
    }

    private void Pump()
    {
        while (_active < _limit && _waiters.First is { } node)
        {
            _waiters.RemoveFirst();
            node.Value.Registration.Unregister();
            if (node.Value.Tcs.TrySetResult()) _active++;
        }
    }
}
