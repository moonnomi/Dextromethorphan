using System.Windows;
using System.Windows.Threading;

namespace Dextromethorphan.App.ViewModels;

internal interface IUiDispatcher
{
    bool CheckAccess();
    void Post(Action action);
    Task InvokeAsync(Action action, CancellationToken cancellationToken = default);
    Task<T> InvokeAsync<T>(Func<T> func, CancellationToken cancellationToken = default);
}

internal sealed class WpfUiDispatcher : IUiDispatcher
{
    public WpfUiDispatcher(Dispatcher? dispatcher = null)
    {
        Dispatcher = dispatcher ?? ResolveDefaultDispatcher();
    }

    public Dispatcher Dispatcher { get; }

    public static Dispatcher ResolveDefaultDispatcher()
    {
        var appDispatcher = Application.Current?.Dispatcher;
        if (appDispatcher is not null
            && !appDispatcher.HasShutdownStarted
            && !appDispatcher.HasShutdownFinished)
            return appDispatcher;

        return Dispatcher.CurrentDispatcher;
    }

    public bool CheckAccess() => Dispatcher.CheckAccess();

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _ = Dispatcher.BeginInvoke(action);
    }

    public async Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        if (Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            throw new OperationCanceledException(cancellationToken);

        await Dispatcher.InvokeAsync(action, DispatcherPriority.Normal, cancellationToken);
    }

    public async Task<T> InvokeAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        cancellationToken.ThrowIfCancellationRequested();
        if (Dispatcher.CheckAccess())
            return func();

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            throw new OperationCanceledException(cancellationToken);

        return await Dispatcher.InvokeAsync(func, DispatcherPriority.Normal, cancellationToken);
    }
}
