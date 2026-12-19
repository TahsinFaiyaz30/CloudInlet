using Microsoft.UI.Dispatching;

namespace CloudInlet.Windows;

// Activity, controller and connector callbacks may all fire for each file. Sample
// the newest state on the dispatcher, leaving room for input and the first paint.
// A pending callback always reads the latest snapshot, including the final one.
internal sealed class WindowRefresh
{
    private int _pending;
    private long _next;

    public void Request(DispatcherQueue dispatcher, Action render)
    {
        if (Interlocked.Exchange(ref _pending, 1) == 0) _ = ScheduleAsync(dispatcher, render);
    }

    private async Task ScheduleAsync(DispatcherQueue dispatcher, Action render)
    {
        long remaining = Volatile.Read(ref _next) - Environment.TickCount64;
        if (remaining > 0) await Task.Delay((int)Math.Min(remaining, 200)).ConfigureAwait(false);
        if (!dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            Volatile.Write(ref _next, Environment.TickCount64 + 200);
            Interlocked.Exchange(ref _pending, 0);
            render();
        })) Interlocked.Exchange(ref _pending, 0);
    }
}
