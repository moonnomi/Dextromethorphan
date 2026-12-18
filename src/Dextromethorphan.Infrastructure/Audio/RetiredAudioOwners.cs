namespace Dextromethorphan.Infrastructure.Audio;

/// <summary>Closes retired decoder owners off the render thread and exposes a shutdown barrier.</summary>
internal sealed class RetiredAudioOwners
{
    private readonly object _sync = new();
    private int _pending;
    private TaskCompletionSource? _idle;

    public void Retire(IDisposable? owner)
    {
        if (owner is null) return;
        lock (_sync) _pending++;
        ThreadPool.QueueUserWorkItem(static work =>
        {
            try { work.Owner.Dispose(); }
            catch { } // disposal failures must not escape a render cleanup worker
            finally { work.Queue.Completed(); }
        }, (Owner: owner, Queue: this), preferLocal: false);
    }

    private void Completed()
    {
        TaskCompletionSource? idle = null;
        lock (_sync)
        {
            if (--_pending == 0)
            {
                idle = _idle;
                _idle = null;
            }
        }
        idle?.TrySetResult();
    }

    // Call only after the provider can no longer submit owners. The render and
    // device locks are never held across this wait.
    public Task WhenIdleAsync()
    {
        lock (_sync)
            return _pending == 0
                ? Task.CompletedTask
                : (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }
}
