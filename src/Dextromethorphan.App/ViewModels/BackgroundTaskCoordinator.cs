using System.Collections.Concurrent;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

internal sealed class BackgroundTaskCoordinator : IDisposable
{
    private readonly IApplicationLog _log;
    private readonly IUiDispatcher _ui;
    private readonly CancellationToken _lifetimeToken;
    private readonly Action<string> _reportStatusError;
    private readonly CancellationTokenSource _settingsFlushCts = new();
    private readonly ConcurrentDictionary<long, Task> _pendingTasks = new();
    private readonly ConcurrentDictionary<long, Task> _pendingSettingsWrites = new();
    private readonly object _slotsGate = new();
    private readonly Dictionary<string, SlotState> _slots = new(StringComparer.Ordinal);
    private long _nextTaskId;
    private volatile bool _shuttingDown;
    private volatile bool _disposed;

    public BackgroundTaskCoordinator(
        IApplicationLog log,
        IUiDispatcher ui,
        CancellationToken lifetimeToken,
        Action<string> reportStatusError)
    {
        _log = log;
        _ui = ui;
        _lifetimeToken = lifetimeToken;
        _reportStatusError = reportStatusError;
    }

    public bool IsShuttingDown => _shuttingDown || _disposed || _lifetimeToken.IsCancellationRequested;

    public void BeginShutdown()
    {
        _shuttingDown = true;
    }

    public Task PersistSettings(
        ISettingsService settings,
        Action<AppSettings> update,
        string settingName)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(update);
        if (_shuttingDown || _disposed) return Task.CompletedTask;

        var id = Interlocked.Increment(ref _nextTaskId);
        var task = PersistSettingsCoreAsync(id, settings, update, settingName);
        if (!task.IsCompleted)
        {
            _pendingSettingsWrites[id] = task;
            _ = task.ContinueWith(
                static (_, state) =>
                {
                    if (state is ValueTuple<BackgroundTaskCoordinator, long> entry)
                        entry.Item1._pendingSettingsWrites.TryRemove(entry.Item2, out Task? _);
                },
                (this, id),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        return task;
    }

    public Task RunTracked(
        string category,
        string operation,
        Func<CancellationToken, Task> work,
        Action<Exception>? onError = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (IsShuttingDown || cancellationToken.IsCancellationRequested)
            return Task.CompletedTask;

        var id = Interlocked.Increment(ref _nextTaskId);
        var task = RunTrackedCoreAsync(category, operation, work, onError, cancellationToken);
        RegisterPendingTask(id, task);
        return task;
    }

    public Task RunLatest(
        string slotKey,
        string category,
        string operation,
        Func<CancellationToken, Task> work,
        Action<Exception>? onError = null,
        bool useThreadPool = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotKey);
        ArgumentNullException.ThrowIfNull(work);
        if (IsShuttingDown) return Task.CompletedTask;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        var state = new SlotState(cts);
        SlotState? previous;
        lock (_slotsGate)
        {
            if (IsShuttingDown)
            {
                state.Release();
                return Task.CompletedTask;
            }

            if (_slots.TryGetValue(slotKey, out previous))
                previous.AddRef();
            _slots[slotKey] = state;
        }

        previous?.CancelAndRelease();

        var id = Interlocked.Increment(ref _nextTaskId);
        var task = useThreadPool
            ? Task.Run(() => ExecuteSlotAsync(slotKey, state, category, operation, work, onError), CancellationToken.None)
            : ExecuteSlotAsync(slotKey, state, category, operation, work, onError);
        RegisterPendingTask(id, task);
        return task;
    }

    public void CancelSlot(string slotKey)
    {
        SlotState? previous;
        lock (_slotsGate)
        {
            if (!_slots.Remove(slotKey, out previous))
                return;
            previous.AddRef();
        }

        previous.CancelAndRelease();
    }

    public void CancelAllSlots()
    {
        SlotState[] active;
        lock (_slotsGate)
        {
            if (_slots.Count == 0) return;
            active = _slots.Values.ToArray();
            foreach (var slot in active)
                slot.AddRef();
            _slots.Clear();
        }

        foreach (var slot in active)
            slot.CancelAndRelease();
    }

    public async Task WaitForSettingsWritesAsync(TimeSpan timeout)
    {
        var pending = _pendingSettingsWrites.Values.ToArray();
        if (pending.Length == 0) return;
        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout);
        }
        catch (TimeoutException exception)
        {
            _log.Write(
                ApplicationLogLevel.Warning,
                "shutdown",
                "settings-flush-timeout",
                new Dictionary<string, object?> { ["pendingCount"] = pending.Length },
                exception);
        }
        catch (OperationCanceledException) { }
    }

    public async Task WaitForPendingAsync(TimeSpan timeout)
    {
        var pending = _pendingTasks.Values.ToArray();
        if (pending.Length == 0) return;
        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout);
        }
        catch (TimeoutException exception)
        {
            _log.Write(
                ApplicationLogLevel.Warning,
                "shutdown",
                "background-tasks-timeout",
                new Dictionary<string, object?> { ["pendingCount"] = pending.Length },
                exception);
        }
        catch (OperationCanceledException) { }
    }

    private void RegisterPendingTask(long id, Task task)
    {
        if (task.IsCompleted) return;
        _pendingTasks[id] = task;
        _ = task.ContinueWith(
            static (_, state) =>
            {
                if (state is ValueTuple<BackgroundTaskCoordinator, long> entry)
                    entry.Item1._pendingTasks.TryRemove(entry.Item2, out Task? _);
            },
            (this, id),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task PersistSettingsCoreAsync(
        long id,
        ISettingsService settings,
        Action<AppSettings> update,
        string settingName)
    {
        try
        {
            await settings.UpdateAsync(update, _settingsFlushCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_settingsFlushCts.IsCancellationRequested || _disposed) { }
        catch (Exception exception)
        {
            _log.Write(
                ApplicationLogLevel.Warning,
                "settings",
                "persist-failed",
                new Dictionary<string, object?>
                {
                    ["setting"] = settingName,
                    ["taskId"] = id
                },
                exception);
            if (!_shuttingDown && !_disposed)
            {
                var message = $"Could not save {settingName} · {exception.GetBaseException().Message}";
                _ui.Post(() => _reportStatusError(message));
            }
        }
    }

    private async Task RunTrackedCoreAsync(
        string category,
        string operation,
        Func<CancellationToken, Task> work,
        Action<Exception>? onError,
        CancellationToken externalToken)
    {
        using var linked = externalToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, externalToken)
            : null;
        var token = linked?.Token ?? _lifetimeToken;
        try
        {
            await work(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _shuttingDown || _lifetimeToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ObserveFailure(category, operation, exception, onError);
        }
    }

    private async Task ExecuteSlotAsync(
        string slotKey,
        SlotState state,
        string category,
        string operation,
        Func<CancellationToken, Task> work,
        Action<Exception>? onError)
    {
        try
        {
            var token = state.Token;
            if (token.IsCancellationRequested) return;
            await work(token);
        }
        catch (OperationCanceledException) when (state.IsCancellationRequested || _shuttingDown || _lifetimeToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ObserveFailure(category, operation, exception, onError);
        }
        finally
        {
            lock (_slotsGate)
            {
                if (_slots.TryGetValue(slotKey, out var current) && ReferenceEquals(current, state))
                    _slots.Remove(slotKey);
            }

            state.Release();
        }
    }

    private void ObserveFailure(
        string category,
        string operation,
        Exception exception,
        Action<Exception>? onError)
    {
        _log.Write(
            ApplicationLogLevel.Warning,
            category,
            $"{operation}-failed",
            exception: exception);
        if (_shuttingDown || _disposed) return;

        if (onError is not null)
        {
            _ui.Post(() =>
            {
                try { onError(exception); }
                catch (Exception handlerException)
                {
                    _log.Write(
                        ApplicationLogLevel.Error,
                        category,
                        $"{operation}-error-handler-failed",
                        exception: handlerException);
                }
            });
            return;
        }

        var message = $"{operation} failed · {exception.GetBaseException().Message}";
        _ui.Post(() => _reportStatusError(message));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shuttingDown = true;
        CancelAllSlots();
        try { _settingsFlushCts.Cancel(); }
        catch (ObjectDisposedException) { }
        _settingsFlushCts.Dispose();
    }

    private sealed class SlotState
    {
        private readonly CancellationTokenSource _cts;
        // Held by ExecuteSlotAsync's finally block; callers holding _slotsGate call AddRef() before releasing the lock.
        private int _refCount = 1;
        private int _cancelled;

        public SlotState(CancellationTokenSource cts)
        {
            _cts = cts;
            Token = cts.Token;
        }

        public CancellationToken Token { get; }
        public bool IsCancellationRequested => Volatile.Read(ref _cancelled) != 0 || Token.IsCancellationRequested;

        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void CancelAndRelease()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                try { _cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            Release();
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                _cts.Dispose();
        }
    }
}
