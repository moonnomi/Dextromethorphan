using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Dextromethorphan.App.Diagnostics;
using Dextromethorphan.App.Performance;
using Dextromethorphan.App.Lyrics;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.App.WindowsIntegration;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Playback;
using Dextromethorphan.Infrastructure.Audio;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;
using Dextromethorphan.Infrastructure.WordTiming;
using Microsoft.Extensions.DependencyInjection;

namespace Dextromethorphan.App;

public partial class App : Application
{
    private readonly ConcurrentQueue<IReadOnlyList<string>> _pendingLaunchArguments = new();
    private SingleInstanceCoordinator? _singleInstance;
    private StartupRecoveryGuard? _startupRecoveryGuard;
    private HighContrastThemeCoordinator? _highContrastThemeCoordinator;
    private bool _restartRequested;
    private PerformanceBenchmarkOptions? _benchmark;
    private readonly ServiceProvider _services = CreateServices();

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<DeveloperDiagnostics>();
        services.AddSingleton<ArtworkPropertyUpdateBatcher>();
        services.AddSingleton<PersistentArtworkThumbnailStore>();
        services.AddSingleton<ArtworkImageService>();
        services.AddSingleton<PerformanceOverlayViewModel>();
        services.AddSingleton<WindowPlacementService>();
        services.AddSingleton<DiagnosticsBundleExporter>();
        services.AddSingleton<UserDataBackupService>();
        services.AddSingleton<DatabaseRecoveryService>();
        services.AddSingleton<DuplicateDetectionService>();
        services.AddSingleton<AudioDecoderCapabilityService>();
        services.AddSingleton<ReplayGainAnalysisService>();
        services.AddSingleton<LyricsDocumentService>();
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(20) });
        services.AddSingleton<LrclibLyricsProvider>();
        services.AddSingleton<AppPaths>();
        services.AddSingleton<IApplicationLog>(x =>
            new StructuredApplicationLog(x.GetRequiredService<AppPaths>()));
        services.AddSingleton<ISettingsService, JsonSettingsService>();
        services.AddSingleton<SqliteLibraryRepository>();
        services.AddSingleton<ILibraryRepository>(x => new DiagnosticLibraryRepository(
            x.GetRequiredService<SqliteLibraryRepository>(),
            x.GetRequiredService<DeveloperDiagnostics>()));
        services.AddSingleton<SqlitePlaylistRepository>();
        services.AddSingleton<IPlaylistRepository>(x => new DiagnosticPlaylistRepository(
            x.GetRequiredService<SqlitePlaylistRepository>(),
            x.GetRequiredService<DeveloperDiagnostics>()));
        services.AddSingleton<IPlaylistInterchangeService, PlaylistInterchangeService>();
        services.AddSingleton<IPlaylistFileService, PlaylistFileService>();
        services.AddSingleton<IPlaylistBackupService, PlaylistBackupService>();
        services.AddSingleton<ITrackMetadataReader, TagLibMetadataReader>();
        services.AddSingleton<IMetadataEditService, TagLibMetadataEditService>();
        services.AddSingleton<IMetadataMatchService, MetadataMatchService>();
        services.AddSingleton<ArtworkCache>();
        services.AddSingleton<IArtworkCache>(x => new DiagnosticArtworkCache(
            x.GetRequiredService<ArtworkCache>(),
            x.GetRequiredService<DeveloperDiagnostics>()));
        services.AddSingleton<ILibraryScanner, LibraryScanner>();
        services.AddSingleton<IAudioEngine, WasapiAudioEngine>();
        services.AddSingleton<IPlaybackQueue, PlaybackQueue>();
        services.AddSingleton<ISleepTimerService, SleepTimerService>();
        services.AddSingleton<IShortcutService, WindowsShortcutService>();
        services.AddSingleton<ISystemMediaTransportService, SystemMediaTransportService>();
        services.AddSingleton<WaveformCacheStore>();
        services.AddSingleton<IWaveformService, WaveformPeakService>();
        services.AddSingleton<IWordTimingService, WordTimingService>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _highContrastThemeCoordinator = new HighContrastThemeCoordinator(this);
        _highContrastThemeCoordinator.Start();
        var benchmark = _benchmark = PerformanceBenchmarkOptions.Parse(e.Args);
        var windowingSmokeOutput = WindowingSmokeOptions.ParseOutputDirectory(e.Args);
        var openSettings = e.Args.Any(argument => argument.Equals(
            "--open-settings",
            StringComparison.OrdinalIgnoreCase));
        var paths = _services.GetRequiredService<AppPaths>();
        var diagnostics = _services.GetRequiredService<DeveloperDiagnostics>();
        var applicationLog = _services.GetRequiredService<IApplicationLog>();
        var startupRecoveryGuard =
            _startupRecoveryGuard = new StartupRecoveryGuard(paths);
        var safeMode = startupRecoveryGuard.Begin(
            e.Args.Any(argument => argument.Equals(
                "--safe-mode",
                StringComparison.OrdinalIgnoreCase)));
        diagnostics.Configure(DeveloperDiagnosticsOptions.Parse(e.Args, benchmark), paths);
        var instanceHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(paths.Root)))[..16];
        _singleInstance = new SingleInstanceCoordinator(
            $"Dextromethorphan-{Environment.UserName}-{instanceHash}");
        if (!await _singleInstance.AcquireOrForwardAsync(e.Args))
        {
            await applicationLog.CompleteAsync();
            Shutdown(0);
            return;
        }
        _singleInstance.ArgumentsReceived += SingleInstanceOnArgumentsReceived;
        applicationLog.Write(
            ApplicationLogLevel.Information,
            "startup",
            "process-started",
            new Dictionary<string, object?>
            {
                ["version"] = typeof(App).Assembly.GetName().Version?.ToString(),
                ["arguments"] = e.Args.Length
            });
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
            {
                diagnostics.Error("runtime", "appdomain.unhandled", exception, new Dictionary<string, object?> { ["terminating"] = args.IsTerminating });
                applicationLog.Write(
                    args.IsTerminating ? ApplicationLogLevel.Critical : ApplicationLogLevel.Error,
                    "runtime",
                    "appdomain-unhandled",
                    new Dictionary<string, object?> { ["terminating"] = args.IsTerminating },
                    exception);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            diagnostics.Error("runtime", "task.unobserved", args.Exception);
            applicationLog.Write(
                ApplicationLogLevel.Error,
                "runtime",
                "task-unobserved",
                exception: args.Exception);
            args.SetObserved();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                diagnostics.Error("runtime", "dispatcher.unhandled", args.Exception,
                    MainWindow is MainWindow main ? new Dictionary<string, object?> { ["view"] = main.ViewModel.CurrentView } : null);
                applicationLog.Write(
                    ApplicationLogLevel.Error,
                    "runtime",
                    "dispatcher-unhandled",
                    MainWindow is MainWindow active
                        ? new Dictionary<string, object?> { ["view"] = active.ViewModel.CurrentView }
                        : null,
                    args.Exception);
                paths.EnsureCreated();
                File.AppendAllText(Path.Combine(paths.Logs, "errors.log"), $"[{DateTimeOffset.Now:O}] {args.Exception}\n\n");
            }
            catch { }
            var canContinue = ErrorContinuationPolicy.CanContinue(args.Exception);
            ErrorDialogResult result;
            try
            {
                result = ErrorDialog.Show(
                    MainWindow,
                    args.Exception,
                    paths.Logs,
                    canContinue,
                    canContinue
                        ? "The operation failed, but the application can continue safely."
                        : "Application state may be inconsistent. Restarting is recommended.");
            }
            catch
            {
                result = ErrorDialogResult.Exit;
            }
            args.Handled = true;
            switch (result)
            {
                case ErrorDialogResult.Continue when canContinue:
                    break;
                case ErrorDialogResult.Restart:
                    _restartRequested = true;
                    Shutdown(-1);
                    break;
                default:
                    Shutdown(-1);
                    break;
            }
        };
        var viewModel = _services.GetRequiredService<MainViewModel>();
        if (safeMode)
            viewModel.EnableSafeMode();
        await viewModel.InitializeShellAsync();
        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.ApplySafeModePresentation();
        applicationLog.Write(ApplicationLogLevel.Information, "startup", "shell-ready");
        var firstContentRendered = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.ContentRendered += (_, _) =>
        {
            var renderedAt = DateTimeOffset.UtcNow;
            if (firstContentRendered.TrySetResult(renderedAt))
                diagnostics.RecordDuration("startup", "process-to-first-render", renderedAt - new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero));
        };
        window.Show();
        EnqueueLaunchArguments(e.Args);
        DrainPendingLaunchArguments();
        if (PerformanceOverlayViewModel.IsRequested(e.Args))
            window.PerformanceOverlay.IsVisible = true;
        var windowShownAt = DateTimeOffset.UtcNow;
        window.BeginStartupPresentation();
        var processStartedAt = new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero);
        var libraryInitialization = window.ViewModel.InitializeLibraryAsync();
        await window.CompleteStartupPresentationAsync();
        if (benchmark is null && windowingSmokeOutput is null && !openSettings) window.RehearseViews();
        if (windowingSmokeOutput is not null)
        {
            Directory.CreateDirectory(windowingSmokeOutput);
            var reportPath = Path.Combine(windowingSmokeOutput, "windowing-smoke.json");
            try
            {
                await libraryInitialization;
                var report = await window.CaptureWindowingSmokeAsync(
                    windowingSmokeOutput,
                    CancellationToken.None);
                await File.WriteAllTextAsync(
                    reportPath,
                    JsonSerializer.Serialize(
                        report,
                        new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception exception)
            {
                await File.WriteAllTextAsync(
                    reportPath,
                    JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1,
                        passed = false,
                        error = exception.GetBaseException().Message,
                        exception = exception.ToString()
                    }, new JsonSerializerOptions { WriteIndented = true }));
            }
            finally
            {
                await window.CloseAfterBenchmarkAsync();
            }
            return;
        }
        if (openSettings)
            window.OpenSettingsWindow();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
        var interactiveAt = DateTimeOffset.UtcNow;
        diagnostics.RecordDuration("startup", "process-to-interactive", interactiveAt - processStartedAt);
        if (benchmark is null)
        {
            _ = ObserveLibraryInitializationAsync(
                window,
                libraryInitialization,
                diagnostics,
                applicationLog,
                startupRecoveryGuard,
                _services.GetRequiredService<DatabaseRecoveryService>(),
                processStartedAt);
            return;
        }

        try
        {
            await libraryInitialization;
            var libraryReadyAt = DateTimeOffset.UtcNow;
            applicationLog.Write(ApplicationLogLevel.Information, "startup", "library-ready");
            startupRecoveryGuard.Complete();
            diagnostics.RecordDuration(
                "startup",
                "process-to-library-ready",
                libraryReadyAt - processStartedAt);
            var firstRenderedAt = firstContentRendered.Task.IsCompletedSuccessfully
                ? firstContentRendered.Task.Result
                : interactiveAt;
            await PerformanceBenchmarkRunner.RunAsync(
                window,
                benchmark,
                new StartupPerformanceTimestamps(processStartedAt, windowShownAt, firstRenderedAt, libraryReadyAt, interactiveAt),
                _services.GetRequiredService<IAudioEngine>(),
                _services.GetRequiredService<ISettingsService>());
        }
        catch (Exception exception)
        {
            var directory = Path.GetDirectoryName(benchmark.OutputPath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(benchmark.OutputPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                error = exception.GetBaseException().Message,
                exception = exception.ToString()
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            await window.CloseAfterBenchmarkAsync();
        }
    }

    private void SingleInstanceOnArgumentsReceived(
        object? sender,
        IReadOnlyList<string> arguments)
    {
        EnqueueLaunchArguments(arguments);
        _ = Dispatcher.BeginInvoke(DrainPendingLaunchArguments);
    }

    private void EnqueueLaunchArguments(IReadOnlyList<string> arguments) =>
        _pendingLaunchArguments.Enqueue(arguments);

    private void DrainPendingLaunchArguments()
    {
        if (MainWindow is not MainWindow window) return;
        while (_pendingLaunchArguments.TryDequeue(out var arguments))
            ActivateAndOpen(window, arguments);
    }

    private async void ActivateAndOpen(
        MainWindow window,
        IReadOnlyList<string> arguments)
    {
        try
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Show();
            window.Activate();
            var targets = LaunchTargetParser.Extract(arguments);
            if (targets.Count > 0)
                await window.ViewModel.OpenLaunchTargetsAsync(targets);
        }
        catch (Exception exception)
        {
            _services.GetRequiredService<IApplicationLog>().Write(
                ApplicationLogLevel.Warning,
                "launch",
                "forwarded-arguments-failed",
                exception: exception);
        }
    }

    private static void StartRestartedApplication()
    {
        try
        {
            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable)) return;
            var start = new ProcessStartInfo(executable) { UseShellExecute = true };
            foreach (var argument in Environment.GetCommandLineArgs().Skip(1))
                start.ArgumentList.Add(argument);
            Process.Start(start);
        }
        catch { }
    }

    private static async Task ObserveLibraryInitializationAsync(
        MainWindow window,
        Task initialization,
        DeveloperDiagnostics diagnostics,
        IApplicationLog applicationLog,
        StartupRecoveryGuard startupRecoveryGuard,
        DatabaseRecoveryService recovery,
        DateTimeOffset processStartedAt)
    {
        try
        {
            await initialization;
            var readyAt = DateTimeOffset.UtcNow;
            diagnostics.RecordDuration(
                "startup",
                "process-to-library-ready",
                readyAt - processStartedAt);
            applicationLog.Write(ApplicationLogLevel.Information, "startup", "library-ready");
            startupRecoveryGuard.Complete();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            diagnostics.Error("startup", "library-initialize", exception);
            applicationLog.Write(
                ApplicationLogLevel.Error,
                "startup",
                "library-initialize",
                exception: exception);
            if (exception.GetBaseException()
                is not DatabaseCorruptionException)
            {
                window.ViewModel.ReportLibraryInitializationFailure(
                    exception);
                return;
            }

            try
            {
                var choice = await window.Dispatcher.InvokeAsync(() =>
                    DatabaseRecoveryDialog.Show(
                        window,
                        exception,
                        recovery.AvailableBackups.FirstOrDefault()));
                switch (choice)
                {
                    case DatabaseRecoveryChoice.RestoreBackup:
                        await recovery.RestoreLatestBackupAsync();
                        break;
                    case DatabaseRecoveryChoice.Rebuild:
                        await recovery.RebuildFromFilesAsync();
                        break;
                    default:
                        window.ViewModel.ReportLibraryInitializationFailure(
                            exception);
                        return;
                }
                await window.ViewModel.RetryLibraryInitializationAsync();
                startupRecoveryGuard.Complete();
            }
            catch (Exception recoveryException)
            {
                diagnostics.Error(
                    "startup",
                    "library-recovery",
                    recoveryException);
                window.ViewModel.ReportLibraryInitializationFailure(
                    recoveryException);
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _services.GetRequiredService<DeveloperDiagnostics>().CompleteAsync().GetAwaiter().GetResult();
            _services.GetRequiredService<IApplicationLog>().CompleteAsync().GetAwaiter().GetResult();
            if (_singleInstance is not null)
            {
                _singleInstance.ArgumentsReceived -= SingleInstanceOnArgumentsReceived;
                _singleInstance.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            _highContrastThemeCoordinator?.Dispose();
            _services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (_benchmark is { MeasureWorkloads: true } benchmark)
            {
                try { PerformanceBenchmarkRunner.ReleaseWorkload(benchmark); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning($"Benchmark scratch retained: {exception.Message}");
                }
            }
            base.OnExit(e);
        }
        if (_restartRequested)
            StartRestartedApplication();
    }
}
