using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace Dextromethorphan.Infrastructure.Library;

public sealed class LibraryScanner(
    ILibraryRepository repository,
    ITrackMetadataReader metadataReader,
    IArtworkCache artworkCache,
    AppPaths paths) : ILibraryScanner
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".mp3", ".m4a", ".mp4", ".alac", ".wav", ".wave", ".aif", ".aiff", ".dsf", ".dff", ".ogg", ".opus", ".aac", ".wma"
    };
    private static readonly HashSet<string> ArtworkExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp"
    };
    private readonly List<FileSystemWatcher> _watchers = [];
    // Each pending worker owns and disposes its source. Cancel/replace/retire are serialized
    // so a second change cannot dispose or cancel a source out from under its worker.
    private readonly object _debounceGate = new();
    private readonly Dictionary<string, CancellationTokenSource> _debounce = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _stateGate = new();
    private readonly AsyncPauseGate _pause = new();
    private readonly ScanCheckpointStore _checkpoints = new(paths);
    private readonly Dictionary<string, LibrarySourceStatus> _sourceStatuses = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _activeScan;
    private ScanLifecycleState _state;
    private int _scanning;

    public bool IsScanning => Volatile.Read(ref _scanning) == 1;
    public ScanLifecycleState State
    {
        get
        {
            lock (_stateGate) return _state;
        }
    }
    public IReadOnlyList<LibrarySourceStatus> SourceStatuses
    {
        get
        {
            lock (_stateGate)
                return _sourceStatuses.Values.OrderBy(x => x.Root, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }
    public event EventHandler<ScanProgress>? ProgressChanged;
    public event EventHandler<LibraryScanFailure>? FailureOccurred;
    public event EventHandler? SourceStatusesChanged;
    public event EventHandler<LibraryFilesChangedEventArgs>? FilesChanged;
    public event Action<string>? ArtworkChanged;

    public async Task ScanAsync(IEnumerable<string> roots, IEnumerable<string>? excluded = null, CancellationToken cancellationToken = default)
    {
        var configuredRoots = CollapseRoots(roots);
        var exclusions = NormalizePaths(excluded ?? []);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (Interlocked.Exchange(ref _scanning, 1) == 1) throw new InvalidOperationException("A library scan is already running.");
        lock (_stateGate)
        {
            _activeScan = linked;
            _state = ScanLifecycleState.Running;
        }
        _pause.Resume();
        var token = linked.Token;
        try
        {
            var validRoots = configuredRoots.Where(Directory.Exists).ToArray();
            foreach (var root in configuredRoots)
                UpdateSourceStatus(root, Directory.Exists(root), IsWatched(root), null, Directory.Exists(root) ? null : "Source is offline.");

            var priorCheckpoint = await _checkpoints.LoadAsync(token);
            var resumed = priorCheckpoint?.Matches(configuredRoots, exclusions) == true;
            var startedAt = resumed ? priorCheckpoint!.StartedAt : DateTimeOffset.UtcNow;
            var processed = 0;
            var discovered = 0;
            var added = 0;
            var updated = 0;
            var failed = 0;
            string? lastPath = null;
            var fileIndex = await repository.GetFileIndexAsync(token);
            foreach (var offlineRoot in configuredRoots.Except(
                         validRoots,
                         StringComparer.OrdinalIgnoreCase))
            {
                var trackCount = await repository.CountUnderRootAsync(
                    offlineRoot,
                    token);
                UpdateSourceStatus(
                    offlineRoot,
                    false,
                    IsWatched(offlineRoot),
                    null,
                    "Source is offline.",
                    trackCount);
            }
            var directoryArtwork = new ConcurrentDictionary<string, ExternalArtworkSelection>(
                StringComparer.OrdinalIgnoreCase);
            var progress = new ScanProgressCoalescer(
                value => ProgressChanged?.Invoke(this, value),
                TimeSpan.FromMilliseconds(100),
                () => State);
            void Report(string? path = null, bool force = false)
            {
                if (path is not null) Volatile.Write(ref lastPath, path);
                progress.Report(
                    new ScanProgress(
                        Volatile.Read(ref discovered),
                        Volatile.Read(ref processed),
                        Volatile.Read(ref added),
                        Volatile.Read(ref updated),
                        Volatile.Read(ref failed),
                        Volatile.Read(ref lastPath),
                        false,
                        State,
                        resumed),
                    force);
            }
            Report(force: true);
            await _checkpoints.SaveAsync(
                new ScanCheckpoint(
                    ScanCheckpoint.CurrentVersion,
                    configuredRoots,
                    exclusions,
                    startedAt,
                    DateTimeOffset.UtcNow,
                    0,
                    0,
                    null),
                token);

            using var checkpointLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var checkpointTask = PersistCheckpointsAsync(
                configuredRoots,
                exclusions,
                startedAt,
                () => Volatile.Read(ref discovered),
                () => Volatile.Read(ref processed),
                () => Volatile.Read(ref lastPath),
                checkpointLifetime.Token);

            var pending = Channel.CreateBounded<PendingWrite>(new BoundedChannelOptions(500)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            var writerTask = Task.Run(async () =>
            {
                var batch = new List<(Track Track, bool IsNew, string SourceRoot)>(250);
                async Task FlushAsync()
                {
                    if (batch.Count == 0) return;
                    try
                    {
                        await repository.UpsertBatchAsync(batch.Select(x => x.Track).ToArray(), token);
                        Interlocked.Add(ref added, batch.Count(x => x.IsNew));
                        Interlocked.Add(ref updated, batch.Count(x => !x.IsNew));
                        Interlocked.Add(ref processed, batch.Count);
                    }
                    catch (Exception exception) when (!IsFatalStorageFailure(exception))
                    {
                        foreach (var item in batch)
                        {
                            try
                            {
                                await repository.UpsertAsync(item.Track, token);
                                if (item.IsNew) Interlocked.Increment(ref added); else Interlocked.Increment(ref updated);
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (Exception itemException) when (
                                !IsFatalStorageFailure(itemException))
                            {
                                Interlocked.Increment(ref failed);
                                ReportFailure(
                                    item.SourceRoot,
                                    item.Track.Path,
                                    itemException);
                            }
                            Interlocked.Increment(ref processed);
                        }
                    }
                    Report(batch[^1].Track.Path);
                    batch.Clear();
                }

                await foreach (var item in pending.Reader.ReadAllAsync(token))
                {
                    await _pause.WaitAsync(token);
                    if (item.CueSheetPath is { } cueSheetPath)
                    {
                        await FlushAsync();
                        try
                        {
                            await repository.ReconcileCueSheetAsync(
                                cueSheetPath,
                                item.Tracks,
                                token);
                            Interlocked.Add(ref added, item.NewCount);
                            Interlocked.Add(
                                ref updated,
                                item.Tracks.Count - item.NewCount);
                        }
                        catch (OperationCanceledException) when (
                            token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception) when (!IsFatalStorageFailure(exception))
                        {
                            Interlocked.Add(ref failed, item.Tracks.Count);
                            ReportFailure(
                                item.SourceRoot,
                                cueSheetPath,
                                exception);
                        }
                        Interlocked.Add(ref processed, item.Tracks.Count);
                        Report(cueSheetPath);
                        continue;
                    }
                    var track = item.Tracks[0];
                    batch.Add((track, item.NewCount == 1, item.SourceRoot));
                    if (batch.Count >= 250) await FlushAsync();
                }
                await FlushAsync();
            }, token);
            _ = writerTask.ContinueWith(
                _ => linked.Cancel(),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted
                | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            var files = Channel.CreateBounded<SourceFile>(new BoundedChannelOptions(1_024)
            {
                SingleReader = false,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait
            });
            var incompleteRoots = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var producerTask = Task.Run(async () =>
            {
                var seenFiles = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var root in validRoots)
                    {
                        foreach (var path in EnumerateFiles(
                                     root,
                                     exclusions,
                                     message => incompleteRoots.TryAdd(root, message)))
                        {
                            if (!seenFiles.Add(path)) continue;
                            await _pause.WaitAsync(token);
                            await files.Writer.WriteAsync(new SourceFile(root, path), token);
                            Interlocked.Increment(ref discovered);
                            Report(path);
                        }
                    }
                    files.Writer.TryComplete();
                }
                catch (Exception exception)
                {
                    files.Writer.TryComplete(exception);
                    throw;
                }
            }, token);
            var sourceLimiters = validRoots.ToDictionary(
                root => root,
                root => new SemaphoreSlim(
                    ScanConcurrencyPolicy.MetadataWorkers(
                        ScanConcurrencyPolicy.Classify(root),
                        Environment.ProcessorCount)),
                StringComparer.OrdinalIgnoreCase);
            var workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);
            var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
            {
                await foreach (var item in files.Reader.ReadAllAsync(token))
                {
                    await _pause.WaitAsync(token);
                    var limiter = sourceLimiters[item.Root];
                    await limiter.WaitAsync(token);
                    try
                    {
                        await ProcessFileAsync(
                            item.Root,
                            item.Path,
                            exclusions,
                            fileIndex,
                            directoryArtwork,
                            pending.Writer,
                            () =>
                            {
                                Interlocked.Increment(ref processed);
                                Report(item.Path);
                            },
                            exception =>
                            {
                                Interlocked.Increment(ref failed);
                                Interlocked.Increment(ref processed);
                                Report(item.Path);
                                FailureOccurred?.Invoke(
                                    this,
                                    new LibraryScanFailure(
                                        item.Root,
                                        item.Path,
                                        exception.GetBaseException().Message,
                                        DateTimeOffset.UtcNow));
                            },
                            token);
                    }
                    finally
                    {
                        limiter.Release();
                    }
                }
            }, token)).ToArray();

            Exception? pipelineFailure = null;
            try
            {
                await producerTask;
            }
            catch (Exception exception)
            {
                pipelineFailure = exception;
                linked.Cancel();
            }
            try
            {
                await Task.WhenAll(workers);
            }
            catch (Exception exception)
            {
                pipelineFailure ??= exception;
                linked.Cancel();
            }
            finally
            {
                pending.Writer.TryComplete(pipelineFailure);
                foreach (var limiter in sourceLimiters.Values) limiter.Dispose();
            }
            Exception? writerFailure = null;
            try
            {
                await writerTask;
            }
            catch (Exception exception)
            {
                writerFailure = exception;
            }
            var scanFailure = writerFailure is not null
                              && writerFailure is not OperationCanceledException
                ? writerFailure
                : pipelineFailure ?? writerFailure;
            if (scanFailure is not null)
                ExceptionDispatchInfo.Capture(scanFailure).Throw();
            var fullyEnumeratedRoots = validRoots
                .Where(root => !incompleteRoots.ContainsKey(root))
                .ToArray();
            await repository.RemoveMissingAsync(fullyEnumeratedRoots, token);
            foreach (var root in validRoots)
            {
                var error = incompleteRoots.TryGetValue(root, out var value) ? value : null;
                var trackCount = await repository.CountUnderRootAsync(root, token);
                UpdateSourceStatus(
                    root,
                    true,
                    IsWatched(root),
                    error is null ? DateTimeOffset.UtcNow : null,
                    error,
                    trackCount);
            }
            checkpointLifetime.Cancel();
            try { await checkpointTask; } catch (OperationCanceledException) { }
            _checkpoints.Complete();
            progress.Report(
                new ScanProgress(
                    discovered,
                    processed,
                    added,
                    updated,
                    failed,
                    null,
                    true,
                    ScanLifecycleState.Idle,
                    resumed),
                force: true);
            FilesChanged?.Invoke(
                this,
                new LibraryFilesChangedEventArgs(
                    [new LibraryFileChange(
                        LibraryFileChangeKind.FullRefresh,
                        string.Empty)]));
        }
        catch
        {
            linked.Cancel();
            throw;
        }
        finally
        {
            _pause.Resume();
            lock (_stateGate)
            {
                _activeScan = null;
                _state = ScanLifecycleState.Idle;
            }
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    public void Pause()
    {
        lock (_stateGate)
        {
            if (_state != ScanLifecycleState.Running) return;
            _state = ScanLifecycleState.Paused;
        }
        _pause.Pause();
    }

    public void Resume()
    {
        lock (_stateGate)
        {
            if (_state != ScanLifecycleState.Paused) return;
            _state = ScanLifecycleState.Running;
        }
        _pause.Resume();
    }

    public void Cancel()
    {
        CancellationTokenSource? active;
        lock (_stateGate)
        {
            if (_state is ScanLifecycleState.Idle or ScanLifecycleState.Cancelling) return;
            _state = ScanLifecycleState.Cancelling;
            active = _activeScan;
        }
        _pause.Resume();
        active?.Cancel();
    }

    public void StartWatching(IEnumerable<string> roots, IEnumerable<string>? excluded = null)
    {
        StopWatching();
        var exclusions = NormalizePaths(excluded ?? []);
        foreach (var root in CollapseRoots(roots).Where(Directory.Exists))
        {
            FileSystemWatcher? watcher = null, directories = null;
            try
            {
                watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                    EnableRaisingEvents = false
                };
                watcher.Created += (_, e) => OnChanged(e.FullPath, root, exclusions);
                watcher.Changed += (_, e) => OnChanged(e.FullPath, root, exclusions);
                watcher.Deleted += (_, e) => OnChanged(e.FullPath, root, exclusions);
                watcher.Renamed += (_, e) => OnRenamed(e, root, exclusions);
                watcher.Error += (_, _) => QueueRootRescan(root, exclusions);
                // A populated directory moved as one unit does not generate a file event
                // for each child. A directory-only filter distinguishes removals from file
                // deletes (even for dotted album names) without a global rescan per file.
                directories = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName,
                    InternalBufferSize = 4096
                };
                directories.Created += (_, e) => OnDirectoryChanged(e.FullPath);
                directories.Deleted += (_, e) => OnDirectoryChanged(e.FullPath);
                directories.Renamed += (_, e) =>
                {
                    if (!IsExcluded(e.OldFullPath, exclusions) || !IsExcluded(e.FullPath, exclusions))
                        QueueRootRescan(root, exclusions);
                };
                directories.Error += (_, _) => QueueRootRescan(root, exclusions);
                void OnDirectoryChanged(string path)
                {
                    if (!IsExcluded(path, exclusions)) QueueRootRescan(root, exclusions);
                }

                watcher.EnableRaisingEvents = true;
                directories.EnableRaisingEvents = true;
                lock (_stateGate) _watchers.AddRange([watcher, directories]);
                watcher = directories = null; // The published pair is owned by StopWatching.
                UpdateSourceStatus(root, true, true, null, null);
            }
            catch (IOException exception)
            {
                UpdateSourceStatus(root, Directory.Exists(root), false, null, exception.Message);
            }
            catch (UnauthorizedAccessException exception)
            {
                UpdateSourceStatus(root, Directory.Exists(root), false, null, exception.Message);
            }
            finally
            {
                watcher?.Dispose();
                directories?.Dispose();
            }
        }
    }

    public void StopWatching()
    {
        FileSystemWatcher[] stopped;
        lock (_stateGate)
        {
            stopped = _watchers.ToArray();
            _watchers.Clear();
            foreach (var (root, status) in _sourceStatuses.ToArray())
                _sourceStatuses[root] = status with { IsWatching = false };
        }
        foreach (var watcher in stopped) watcher.Dispose();
        lock (_debounceGate)
        {
            var pending = _debounce.Values.ToArray();
            _debounce.Clear();
            foreach (var source in pending) source.Cancel();
        }
        SourceStatusesChanged?.Invoke(this, EventArgs.Empty);
    }

    private CancellationTokenSource BeginDebounce(string key)
    {
        lock (_debounceGate)
        {
            if (_debounce.TryGetValue(key, out var previous)) previous.Cancel();
            return _debounce[key] = new CancellationTokenSource();
        }
    }

    private void EndDebounce(string key, CancellationTokenSource source)
    {
        lock (_debounceGate)
        {
            if (_debounce.TryGetValue(key, out var active) && ReferenceEquals(active, source))
                _debounce.Remove(key);
            source.Dispose();
        }
    }

    private static bool IsExcluded(string path, IReadOnlyList<string> exclusions) =>
        exclusions.Any(excluded => IsWithin(path, excluded));

    private void OnChanged(string path, string root, IReadOnlyList<string> exclusions)
    {
        if (IsExcluded(path, exclusions)) return;
        if (IsLibraryFile(path)) QueueFileUpdate(path, root, exclusions);
        else if (ArtworkExtensions.Contains(Path.GetExtension(path))) ArtworkChanged?.Invoke(path);
    }

    private void OnRenamed(RenamedEventArgs e, string root, IReadOnlyList<string> exclusions)
    {
        var oldExcluded = IsExcluded(e.OldFullPath, exclusions);
        var newExcluded = IsExcluded(e.FullPath, exclusions);
        if (oldExcluded || newExcluded)
        {
            // Crossing the boundary is an arrival/departure, not a relink to a private path.
            if (!newExcluded) OnChanged(e.FullPath, root, exclusions);
            if (!oldExcluded) OnChanged(e.OldFullPath, root, exclusions);
            return;
        }
        if (Path.GetExtension(e.FullPath).Equals(".cue", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(e.OldFullPath).Equals(".cue", StringComparison.OrdinalIgnoreCase)
            || FindReferencingCueSheets(e.OldFullPath).Count > 0)
        {
            if (IsLibraryFile(e.OldFullPath)) QueueFileUpdate(e.OldFullPath, root, exclusions);
            if (IsLibraryFile(e.FullPath)) QueueFileUpdate(e.FullPath, root, exclusions);
            return;
        }
        if (IsLibraryFile(e.FullPath))
            QueueRenameUpdate(e.OldFullPath, e.FullPath);
        else if (IsLibraryFile(e.OldFullPath))
            QueueFileUpdate(e.OldFullPath, root, exclusions);
        else if (ArtworkExtensions.Contains(Path.GetExtension(e.FullPath))) ArtworkChanged?.Invoke(e.FullPath);
        if (ArtworkExtensions.Contains(Path.GetExtension(e.OldFullPath))) ArtworkChanged?.Invoke(e.OldFullPath);
    }

    private void QueueFileUpdate(string path, string watcherRoot, IReadOnlyList<string> exclusions)
    {
        var source = BeginDebounce(path);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(800, source.Token);
                if (Path.GetExtension(path).Equals(".cue", StringComparison.OrdinalIgnoreCase))
                {
                    await ReconcileWatchedCueAsync(path, watcherRoot, exclusions, source.Token);
                    return;
                }
                var referencingCueSheets = FindReferencingCueSheets(path);
                if (referencingCueSheets.Count > 0)
                {
                    if (!File.Exists(path))
                        await repository.MarkMissingAsync([path], source.Token);
                    foreach (var cueSheet in referencingCueSheets)
                        QueueFileUpdate(cueSheet, watcherRoot, exclusions);
                    FilesChanged?.Invoke(this, new LibraryFilesChangedEventArgs(
                        [new LibraryFileChange(LibraryFileChangeKind.FullRefresh, path)]));
                    return;
                }
                if (File.Exists(path))
                {
                    var preferredArtwork = ExternalArtworkResolver.FindPreferredForMedia(
                        path,
                        source.Token);
                    var track = await CacheArtworkAsync(
                        await metadataReader.ReadAsync(path, source.Token),
                        preferredArtwork,
                        source.Token);
                    await repository.UpsertAsync(track, source.Token);
                    FilesChanged?.Invoke(
                        this,
                        new LibraryFilesChangedEventArgs(
                            [new LibraryFileChange(
                                LibraryFileChangeKind.AddedOrUpdated,
                                path)]));
                }
                else
                {
                    await repository.MarkMissingAsync([path], source.Token);
                    FilesChanged?.Invoke(
                        this,
                        new LibraryFilesChangedEventArgs(
                            [new LibraryFileChange(
                                LibraryFileChangeKind.Missing,
                                path)]));
                }
                await RefreshContainingSourceStatusAsync(path, source.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                ReportFailure(SourceRootFor(path), path, exception);
            }
            finally { EndDebounce(path, source); }
        });
    }

    private async Task ReconcileWatchedCueAsync(string path, string watcherRoot, IReadOnlyList<string> exclusions, CancellationToken token)
    {
        var previous = await repository.GetActiveCueMediaPathsAsync(path, token);
        IReadOnlyList<Track> entries = [];
        if (File.Exists(path))
        {
            // Only full scans report how many virtual tracks were added. A watched
            // sheet is reconciled directly, without indexing every file in the library.
            var cue = await ReadCueTracksAsync(
                path,
                fileIndex: null,
                new ConcurrentDictionary<string, ExternalArtworkSelection>(StringComparer.OrdinalIgnoreCase),
                exclusions, token);
            entries = cue.Tracks;
        }

        // A deleted sheet has no raw row to mark missing: reconcile all of its virtual IDs.
        await repository.ReconcileCueSheetAsync(path, entries, token);
        var retainedMedia = entries.Select(track => track.EffectiveMediaPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var media in previous)
        {
            token.ThrowIfCancellationRequested();
            if (retainedMedia.Contains(media) || IsExcluded(media, exclusions) || !IsWithin(media, watcherRoot)
                || !File.Exists(media) || FindReferencingCueSheets(media).Count != 0)
                continue;

            try
            {
                // An image first discovered through a CUE may never have had a standalone
                // row. Restore just released images, not every file under a watched root.
                var prior = await repository.GetByPathAsync(media, token);
                var info = new FileInfo(media);
                if (prior is { IsMissing: false } && prior.FileSize == info.Length
                    && prior.FileModifiedAt.ToUnixTimeMilliseconds() == new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds())
                    continue;
                var preferred = ExternalArtworkResolver.FindPreferredForMedia(media, token);
                await repository.UpsertAsync(await CacheArtworkAsync(
                    await metadataReader.ReadAsync(media, token), preferred, token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) when (!IsFatalStorageFailure(exception))
            {
                ReportFailure(watcherRoot, media, exception);
            }
        }

        // The changed sheet affects virtual paths and perhaps a standalone path too.
        FilesChanged?.Invoke(this, new LibraryFilesChangedEventArgs(
            [new LibraryFileChange(LibraryFileChangeKind.FullRefresh, path)]));
        await RefreshContainingSourceStatusAsync(path, token);
    }

    private void QueueRenameUpdate(string previousPath, string path)
    {
        var key = previousPath + "\0" + path;
        var source = BeginDebounce(key);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, source.Token);
                if (!File.Exists(path))
                {
                    await repository.MarkMissingAsync([previousPath], source.Token);
                    FilesChanged?.Invoke(
                        this,
                        new LibraryFilesChangedEventArgs(
                            [new LibraryFileChange(
                                LibraryFileChangeKind.Missing,
                                previousPath)]));
                    return;
                }
                var preferredArtwork = ExternalArtworkResolver.FindPreferredForMedia(
                    path,
                    source.Token);
                var replacement = await CacheArtworkAsync(
                    await metadataReader.ReadAsync(path, source.Token),
                    preferredArtwork,
                    source.Token);
                await repository.RelinkAsync(
                    previousPath,
                    replacement,
                    source.Token);
                FilesChanged?.Invoke(
                    this,
                    new LibraryFilesChangedEventArgs(
                        [new LibraryFileChange(
                            LibraryFileChangeKind.Relinked,
                            path,
                            previousPath)]));
                await RefreshContainingSourceStatusAsync(path, source.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                ReportFailure(SourceRootFor(path), path, exception);
            }
            finally { EndDebounce(key, source); }
        });
    }

    private void QueueRootRescan(string root, IReadOnlyList<string> exclusions)
    {
        var key = "rescan\0" + root;
        var source = BeginDebounce(key);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(800, source.Token);
                while (true)
                {
                    while (IsScanning)
                        await Task.Delay(500, source.Token);
                    try
                    {
                        await ScanAsync(
                            [root], exclusions,
                            cancellationToken: source.Token);
                        break;
                    }
                    catch (InvalidOperationException) when (IsScanning)
                    {
                        // Another scan won the race after the idle check.
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                ReportFailure(root, root, exception);
            }
            finally { EndDebounce(key, source); }
        });
    }

    private async Task ProcessFileAsync(
        string sourceRoot,
        string path,
        IReadOnlyList<string> exclusions,
        IReadOnlyDictionary<string, LibraryFileStamp> fileIndex,
        ConcurrentDictionary<string, ExternalArtworkSelection> directoryArtwork,
        ChannelWriter<PendingWrite> pending,
        Action unchanged,
        Action<Exception> failed,
        CancellationToken cancellationToken)
    {
        try
        {
            if (Path.GetExtension(path).Equals(
                    ".cue",
                    StringComparison.OrdinalIgnoreCase))
            {
                var cueTracks = await ReadCueTracksAsync(
                    path,
                    fileIndex,
                    directoryArtwork, exclusions,
                    cancellationToken);
                await pending.WriteAsync(
                    new PendingWrite(
                        cueTracks.Tracks,
                        path,
                        cueTracks.NewCount,
                        sourceRoot),
                    cancellationToken);
                return;
            }
            var info = new FileInfo(path);
            fileIndex.TryGetValue(path, out var existing);
            var preferredArtwork = PreferredArtwork(path, directoryArtwork, cancellationToken);
            if (existing is not null
                && !existing.IsMissing
                && existing.ModifiedAt.ToUnixTimeMilliseconds()
                    == new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds()
                && existing.Size == info.Length)
            {
                var desiredArtwork = preferredArtwork;
                if (desiredArtwork is null && existing.ArtworkPath is { Length: > 0 } staleArtwork)
                {
                    // A rejected external cover can still exist; the resolver already
                    // inspected it once this scan. A valid managed cover needs no reread.
                    if (artworkCache.IsManagedPath(staleArtwork) && File.Exists(staleArtwork))
                    {
                        unchanged();
                        return;
                    }
                    var fromTags = await CacheArtworkAsync(
                        await metadataReader.ReadAsync(path, cancellationToken), null, cancellationToken);
                    desiredArtwork = fromTags.ArtworkPath;
                }

                if (!string.Equals(desiredArtwork, existing.ArtworkPath, StringComparison.OrdinalIgnoreCase))
                {
                    // Only the artwork changed. Do not replace library-only titles,
                    // comments or other user edits with a snapshot of the media tags.
                    var persisted = await repository.GetByPathAsync(path, cancellationToken);
                    if (persisted is { IsMissing: false } && persisted.Id == existing.Id
                        && persisted.FileModifiedAt == existing.ModifiedAt && persisted.FileSize == existing.Size)
                    {
                        await pending.WriteAsync(PendingWrite.Single(
                            persisted with { ArtworkPath = desiredArtwork, Artwork = null }, false, sourceRoot),
                            cancellationToken);
                        return;
                    }
                }
                unchanged();
                return;
            }
            var track = await CacheArtworkAsync(
                await metadataReader.ReadAsync(path, cancellationToken),
                preferredArtwork,
                cancellationToken);
            await pending.WriteAsync(
                PendingWrite.Single(track, existing is null, sourceRoot),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            failed(exception);
        }
    }

    private async Task<CueTrackBatch> ReadCueTracksAsync(
        string path,
        IReadOnlyDictionary<string, LibraryFileStamp>? fileIndex,
        ConcurrentDictionary<string, ExternalArtworkSelection> directoryArtwork,
        IReadOnlyList<string> exclusions,
        CancellationToken cancellationToken)
    {
        var cue = CueSheetParser.Parse(path);
        var cueInfo = new FileInfo(path);
        var baseTracks = new Dictionary<string, Track>(
            StringComparer.OrdinalIgnoreCase);
        var result = new List<Track>(cue.Tracks.Count);
        var newCount = 0;
        foreach (var cueTrack in cue.Tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsExcluded(cueTrack.MediaPath, exclusions)) continue;
            if (!SupportedExtensions.Contains(
                    Path.GetExtension(cueTrack.MediaPath)))
                throw new NotSupportedException(
                    $"CUE references unsupported media '{Path.GetExtension(cueTrack.MediaPath)}'.");
            if (!File.Exists(cueTrack.MediaPath))
                throw new FileNotFoundException(
                    "CUE referenced media is unavailable.",
                    cueTrack.MediaPath);
            if (!baseTracks.TryGetValue(
                    cueTrack.MediaPath,
                    out var baseTrack))
            {
                var preferredArtwork = PreferredArtwork(
                    cueTrack.MediaPath,
                    directoryArtwork,
                    cancellationToken);
                baseTrack = await CacheArtworkAsync(
                    await metadataReader.ReadAsync(
                        cueTrack.MediaPath,
                        cancellationToken),
                    preferredArtwork,
                    cancellationToken);
                baseTracks.Add(cueTrack.MediaPath, baseTrack);
            }

            var end = cueTrack.End ?? baseTrack.Duration;
            if (end <= cueTrack.Start
                || end > baseTrack.Duration + TimeSpan.FromSeconds(1))
                throw new InvalidDataException(
                    $"CUE track {cueTrack.Number:00} has invalid boundaries.");
            if (end > baseTrack.Duration) end = baseTrack.Duration;
            var virtualPath = cueTrack.VirtualPath(cue.Path);
            if (fileIndex is not null && !fileIndex.ContainsKey(virtualPath)) newCount++;
            var mediaInfo = new FileInfo(cueTrack.MediaPath);
            var modified = cueInfo.LastWriteTimeUtc > mediaInfo.LastWriteTimeUtc
                ? cueInfo.LastWriteTimeUtc
                : mediaInfo.LastWriteTimeUtc;
            result.Add(baseTrack with
            {
                Id = 0,
                Path = virtualPath,
                MediaPath = cueTrack.MediaPath,
                CueSheetPath = cue.Path,
                SegmentStart = cueTrack.Start,
                SegmentEnd = end,
                Title = cueTrack.Title,
                Artist = string.IsNullOrWhiteSpace(cueTrack.Performer)
                    ? baseTrack.Artist
                    : cueTrack.Performer,
                AlbumArtist = string.IsNullOrWhiteSpace(cue.Performer)
                    ? baseTrack.AlbumArtist
                    : cue.Performer,
                Album = cue.Title,
                Genre = string.IsNullOrWhiteSpace(cue.Genre)
                    ? baseTrack.Genre
                    : cue.Genre,
                Year = cue.Year == 0 ? baseTrack.Year : cue.Year,
                TrackNumber = cueTrack.Number,
                DiscNumber = cue.DiscNumber == 0
                    ? baseTrack.DiscNumber
                    : cue.DiscNumber,
                Duration = end - cueTrack.Start,
                Chapters = SliceChapters(
                    baseTrack.Chapters,
                    cueTrack.Start,
                    end),
                FileModifiedAt = new DateTimeOffset(
                    modified,
                    TimeSpan.Zero),
                FileSize = mediaInfo.Length,
                IsMissing = false
            });
        }
        return new CueTrackBatch(result, newCount);
    }

    private static IReadOnlyList<AudioChapter> SliceChapters(
        IReadOnlyList<AudioChapter> chapters,
        TimeSpan start,
        TimeSpan end) =>
        chapters
            .Where(chapter => chapter.Start < end
                              && chapter.End > start)
            .Select(chapter => new AudioChapter(
                chapter.Title,
                chapter.Start <= start
                    ? TimeSpan.Zero
                    : chapter.Start - start,
                chapter.End >= end
                    ? end - start
                    : chapter.End - start))
            .Where(chapter => chapter.End > chapter.Start)
            .ToArray();

    private async Task PersistCheckpointsAsync(
        IReadOnlyList<string> roots,
        IReadOnlyList<string> excluded,
        DateTimeOffset startedAt,
        Func<int> discovered,
        Func<int> processed,
        Func<string?> lastPath,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            await _checkpoints.SaveAsync(
                new ScanCheckpoint(
                    ScanCheckpoint.CurrentVersion,
                    roots,
                    excluded,
                    startedAt,
                    DateTimeOffset.UtcNow,
                    discovered(),
                    processed(),
                    lastPath()),
                cancellationToken);
        }
    }

    private void UpdateSourceStatus(
        string root,
        bool online,
        bool watching,
        DateTimeOffset? successfulScan,
        string? error,
        long? trackCount = null)
    {
        var fullRoot = Path.GetFullPath(root);
        lock (_stateGate)
        {
            _sourceStatuses.TryGetValue(fullRoot, out var existing);
            _sourceStatuses[fullRoot] = new LibrarySourceStatus(
                fullRoot,
                ScanConcurrencyPolicy.Classify(fullRoot),
                online,
                watching,
                successfulScan ?? existing?.LastSuccessfulScan,
                error,
                trackCount ?? existing?.TrackCount ?? 0);
        }
        SourceStatusesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RefreshContainingSourceStatusAsync(
        string path,
        CancellationToken cancellationToken)
    {
        string[] roots;
        lock (_stateGate)
            roots = _sourceStatuses.Keys
                .Where(root => IsWithin(path, root))
                .ToArray();
        foreach (var root in roots)
        {
            var count = await repository.CountUnderRootAsync(
                root,
                cancellationToken);
            UpdateSourceStatus(
                root,
                Directory.Exists(root),
                IsWatched(root),
                null,
                Directory.Exists(root) ? null : "Source is offline.",
                count);
        }
    }

    private bool IsWatched(string root)
    {
        lock (_stateGate)
            return _watchers.Any(watcher => watcher.Path.Equals(root, StringComparison.OrdinalIgnoreCase));
    }

    private string SourceRootFor(string path)
    {
        lock (_stateGate)
            return _sourceStatuses.Keys
                       .Where(root => IsWithin(path, root))
                       .OrderByDescending(root => root.Length)
                       .FirstOrDefault()
                   ?? Path.GetDirectoryName(path)
                   ?? path;
    }

    private void ReportFailure(
        string sourceRoot,
        string path,
        Exception exception) =>
        FailureOccurred?.Invoke(
            this,
            new LibraryScanFailure(
                sourceRoot,
                path,
                exception.GetBaseException().Message,
                DateTimeOffset.UtcNow));

    private static bool IsFatalStorageFailure(Exception exception) =>
        exception is SqliteException
        {
            SqliteErrorCode: 10 or 13 or 14
        };

    private async Task<Track> CacheArtworkAsync(
        Track track,
        string? preferredArtwork,
        CancellationToken cancellationToken)
    {
        if (preferredArtwork is not null)
            return track with { ArtworkPath = preferredArtwork, Artwork = null };
        if (track.Artwork is not { Length: > 0 }) return track;
        var cached = await artworkCache.StoreAsync(track.Path, track.FileModifiedAt, track.Artwork, cancellationToken);
        return track with { ArtworkPath = cached, Artwork = null };
    }

    private static string? PreferredArtwork(
        string mediaPath,
        ConcurrentDictionary<string, ExternalArtworkSelection> selections,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(mediaPath) ?? string.Empty;
        return selections.GetOrAdd(
            directory,
            path => new ExternalArtworkSelection(
                ExternalArtworkResolver.FindPreferredInDirectory(path, cancellationToken))).Path;
    }

    private static IEnumerable<string> EnumerateFiles(
        string root,
        IReadOnlyList<string> exclusions,
        Action<string> reportIncomplete)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            if (exclusions.Any(x => IsWithin(directory, x))) continue;
            string canonical;
            try
            {
                canonical = CanonicalPath.Physical(directory);
                if (!visited.Add(canonical)) continue;
                var attributes = File.GetAttributes(canonical);
                if ((attributes & FileAttributes.ReparsePoint) != 0 && !canonical.Equals(root, StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                reportIncomplete($"{directory}: {exception.Message}");
                continue;
            }

            string[] files;
            string[] directories;
            try
            {
                files = Directory.GetFiles(canonical);
                directories = Directory.GetDirectories(canonical);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                reportIncomplete($"{directory}: {exception.Message}");
                continue;
            }
            var cueSheets = files
                .Where(file => Path.GetExtension(file).Equals(
                    ".cue",
                    StringComparison.OrdinalIgnoreCase))
                .Select(CanonicalPath.Physical)
                .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var cueMedia = cueSheets
                .SelectMany(CueSheetParser.ReferencedMediaFiles)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var cueSheet in cueSheets) yield return cueSheet;
            foreach (var file in files)
            {
                if (!SupportedExtensions.Contains(Path.GetExtension(file)))
                    continue;
                var normalized = CanonicalPath.Physical(file);
                if (!cueMedia.Contains(normalized)) yield return normalized;
            }
            foreach (var child in directories)
                pending.Push(child);
        }
    }

    private static string[] CollapseRoots(IEnumerable<string> roots)
    {
        var normalized = NormalizePaths(roots)
            .OrderBy(path => path.Length)
            .ToArray();
        var result = new List<string>(normalized.Length);
        foreach (var root in normalized)
        {
            if (result.Any(parent => IsWithin(root, parent))) continue;
            result.Add(root);
        }
        return result.ToArray();
    }

    private static string[] NormalizePaths(IEnumerable<string> paths) =>
        paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(CanonicalPath.Physical)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar) && !Path.IsPathRooted(relative);
    }

    private static bool IsLibraryFile(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path))
        || Path.GetExtension(path).Equals(
            ".cue",
            StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> FindReferencingCueSheets(
        string mediaPath)
    {
        var directory = Path.GetDirectoryName(mediaPath);
        if (directory is null || !Directory.Exists(directory)) return [];
        var normalized = CanonicalPath.Physical(mediaPath);
        try
        {
            return Directory.EnumerateFiles(
                    directory,
                    "*.cue",
                    SearchOption.TopDirectoryOnly)
                .Where(cue => CueSheetParser.ReferencedMediaFiles(cue)
                    .Contains(normalized))
                .Select(CanonicalPath.Physical)
                .ToArray();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public ValueTask DisposeAsync()
    {
        Cancel();
        StopWatching();
        return ValueTask.CompletedTask;
    }

    private readonly record struct SourceFile(string Root, string Path);
    private readonly record struct ExternalArtworkSelection(string? Path);
    private sealed record PendingWrite(
        IReadOnlyList<Track> Tracks,
        string? CueSheetPath,
        int NewCount,
        string SourceRoot)
    {
        public static PendingWrite Single(
            Track track,
            bool isNew,
            string sourceRoot) =>
            new([track], null, isNew ? 1 : 0, sourceRoot);
    }
    private sealed record CueTrackBatch(
        IReadOnlyList<Track> Tracks,
        int NewCount);
}
