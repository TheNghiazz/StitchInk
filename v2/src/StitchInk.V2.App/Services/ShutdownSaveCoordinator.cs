namespace StitchInk.V2.App.Services;

/// <summary>
/// Thread-safe tracker for document pages modified since the last save.
/// </summary>
public sealed class DirtyPageTracker
{
    private readonly object _lock = new();
    private readonly HashSet<int> _dirtyPages = new();
    private bool _allDirty;

    public bool HasDirtyPages
    {
        get
        {
            lock (_lock)
            {
                return _allDirty || _dirtyPages.Count > 0;
            }
        }
    }

    public void MarkDirty(int pageIndex)
    {
        if (pageIndex < 0)
            return;

        lock (_lock)
        {
            if (!_allDirty)
                _dirtyPages.Add(pageIndex);
        }
    }

    public void MarkAllDirty(int pageCount)
    {
        if (pageCount <= 0)
            return;

        lock (_lock)
        {
            _allDirty = true;
            _dirtyPages.Clear();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _allDirty = false;
            _dirtyPages.Clear();
        }
    }

    public IReadOnlyList<int> SnapshotDirtyPages(int totalPages)
    {
        if (totalPages <= 0)
            return Array.Empty<int>();

        lock (_lock)
        {
            if (_allDirty)
            {
                int[] all = new int[totalPages];
                for (int i = 0; i < totalPages; i++)
                    all[i] = i;
                return all;
            }

            if (_dirtyPages.Count == 0)
                return Array.Empty<int>();

            var snapshot = new List<int>(_dirtyPages.Count);
            foreach (int index in _dirtyPages)
            {
                if (index >= 0 && index < totalPages)
                    snapshot.Add(index);
            }

            snapshot.Sort();
            return snapshot;
        }
    }
}

/// <summary>
/// Runs shutdown flush work under a strict wall-clock timeout without deadlocking on UI contexts.
/// </summary>
public static class ShutdownSaveCoordinator
{
    public static async Task<bool> ExecuteWithTimeoutAsync(Func<CancellationToken, Task> work, TimeSpan timeout)
    {
        if (work is null)
            return false;

        TimeSpan effectiveTimeout = timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;

        using var workCts = new CancellationTokenSource();
        using var delayCts = new CancellationTokenSource();

        Task workTask;
        try
        {
            workTask = work(workCts.Token);
        }
        catch
        {
            return false;
        }

        if (workTask is null)
            return false;

        Task delayTask = Task.Delay(effectiveTimeout, delayCts.Token);
        Task completed = await Task.WhenAny(workTask, delayTask).ConfigureAwait(false);
        if (completed != workTask)
        {
            try
            {
                workCts.Cancel();
            }
            catch
            {
            }

            // Observe any late exception so timed-out work cannot trigger UnobservedTaskException.
            _ = workTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return false;
        }

        try
        {
            delayCts.Cancel();
        }
        catch
        {
        }

        try
        {
            await workTask.ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
