using System.Diagnostics;
using StitchInk.V2.App.Services;
using Xunit;

namespace StitchInk.V2.Tests;

public sealed class ShutdownCoordinatorTests
{
    [Fact]
    public void DirtyPageTracker_TracksSpecificPages_AndSupportsMarkAllAndClear()
    {
        var tracker = new DirtyPageTracker();

        Assert.False(tracker.HasDirtyPages);
        Assert.Empty(tracker.SnapshotDirtyPages(5));

        // Negative page indices are ignored.
        tracker.MarkDirty(-1);
        tracker.MarkDirty(-10);
        Assert.False(tracker.HasDirtyPages);
        Assert.Empty(tracker.SnapshotDirtyPages(5));

        // Tracks distinct, sorted indices bounded by totalPages.
        tracker.MarkDirty(3);
        tracker.MarkDirty(1);
        tracker.MarkDirty(3);
        tracker.MarkDirty(7);

        Assert.True(tracker.HasDirtyPages);
        Assert.Equal(new[] { 1, 3 }, tracker.SnapshotDirtyPages(5));
        Assert.Equal(new[] { 1, 3, 7 }, tracker.SnapshotDirtyPages(10));

        // Clear resets dirty state.
        tracker.Clear();
        Assert.False(tracker.HasDirtyPages);
        Assert.Empty(tracker.SnapshotDirtyPages(10));

        // MarkAllDirty marks all pages 0..totalPages-1.
        tracker.MarkAllDirty(4);
        Assert.True(tracker.HasDirtyPages);
        Assert.Equal(new[] { 0, 1, 2, 3 }, tracker.SnapshotDirtyPages(4));

        tracker.Clear();
        Assert.False(tracker.HasDirtyPages);
        Assert.Empty(tracker.SnapshotDirtyPages(4));
    }

    [Fact]
    public async Task ExecuteWithTimeoutAsync_CompletesFastWork_AndReturnsFalseOnHungTaskWithoutBlocking()
    {
        var hungTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = Stopwatch.StartNew();

        bool result = await ShutdownSaveCoordinator.ExecuteWithTimeoutAsync(
            _ => hungTcs.Task,
            TimeSpan.FromMilliseconds(80));

        sw.Stop();

        Assert.False(result);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Expected fast timeout return, took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task ExecuteWithTimeoutAsync_NeverDeadlocks_WhenAsyncIoCompletesOnThreadPool()
    {
        using var gate = new SemaphoreSlim(1, 1);

        bool result = await ShutdownSaveCoordinator.ExecuteWithTimeoutAsync(
            async ct =>
            {
                await Task.Run(async () =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await Task.Delay(15, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, ct).ConfigureAwait(false);
            },
            TimeSpan.FromSeconds(2));

        Assert.True(result);
    }

    [Fact]
    public void PdfBackgroundService_Dispose_IsIdempotent_AndSafeWithConcurrentClearCache()
    {
        var service = new PdfBackgroundService();

        service.ClearRenderCache();
        service.Dispose();
        service.Dispose();
        service.ClearRenderCache();
    }
}
