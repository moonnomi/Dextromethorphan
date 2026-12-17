using System.Runtime.InteropServices;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;
using Windows.Media;
using WinRT;

namespace Dextromethorphan.App.WindowsIntegration;

public sealed class SystemMediaTransportService : ISystemMediaTransportService
{
    private static readonly Guid InteropId = new("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A");
    private static readonly Guid ControlsId = new("99FA3FF4-1742-42A6-902E-087D41F965EC");
    private static readonly TimeSpan TimelineThrottleInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TimelineSeekJumpTolerance = TimeSpan.FromSeconds(1.5);

    private readonly object _sync = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private IControlsAdapter? _controls;
    private TransportStateKey? _lastTransportState;
    private MetadataKey? _lastMetadata;
    private PlaybackState? _lastTimelineState;
    private TimeSpan _lastTimelinePosition;
    private TimeSpan _lastTimelineDuration;
    private DateTimeOffset _lastTimelineUpdate;
    private bool _hasTimelineUpdate;
    private PlaybackSnapshot? _pendingSnapshot;
    private bool _pendingHasPrevious;
    private bool _pendingHasNext;
    private bool _disposed;

    public SystemMediaTransportService()
        : this(null, null)
    {
    }

    internal SystemMediaTransportService(IControlsAdapter? controls, Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        if (controls is not null)
        {
            _controls = controls;
            ConfigureControls(controls);
        }
    }

    public event EventHandler<MediaTransportCommandEventArgs>? CommandReceived;
    public bool IsAvailable
    {
        get { lock (_sync) return _controls is not null; }
    }
    public string? Error { get; private set; }

    public void Attach(nint windowHandle)
    {
        PlaybackSnapshot? pendingSnapshot = null;
        bool pendingHasPrevious = false;
        bool pendingHasNext = false;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_controls is not null) return;
            if (windowHandle == 0) throw new ArgumentException("A valid window handle is required.", nameof(windowHandle));
            nint className = 0;
            nint factoryPointer = 0;
            nint controlsPointer = 0;
            try
            {
                Marshal.ThrowExceptionForHR(WindowsCreateString("Windows.Media.SystemMediaTransportControls", 37, out className));
                var interopId = InteropId;
                Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, ref interopId, out factoryPointer));
                var factory = (ISystemMediaTransportControlsInterop)Marshal.GetObjectForIUnknown(factoryPointer);
                var controlsId = ControlsId;
                Marshal.ThrowExceptionForHR(factory.GetForWindow(windowHandle, ref controlsId, out controlsPointer));
                var winrtControls = MarshalInterface<SystemMediaTransportControls>.FromAbi(controlsPointer);
                _controls = new WinRtControlsAdapter(winrtControls);
                ResetCachedPresentationState();
                ConfigureControls(_controls);
                Error = null;
                if (_pendingSnapshot is not null)
                {
                    pendingSnapshot = _pendingSnapshot;
                    pendingHasPrevious = _pendingHasPrevious;
                    pendingHasNext = _pendingHasNext;
                }
            }
            catch (Exception exception)
            {
                Error = "System media controls are unavailable: " + exception.Message;
                _controls = null;
                ResetCachedPresentationState();
            }
            finally
            {
                if (controlsPointer != 0) MarshalInterface<SystemMediaTransportControls>.DisposeAbi(controlsPointer);
                if (factoryPointer != 0) Marshal.Release(factoryPointer);
                if (className != 0) WindowsDeleteString(className);
            }
        }

        if (pendingSnapshot is not null)
            Update(pendingSnapshot, pendingHasPrevious, pendingHasNext);
    }

    public void Update(PlaybackSnapshot snapshot, bool hasPrevious, bool hasNext)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_sync)
        {
            if (_disposed) return;
            _pendingSnapshot = snapshot;
            _pendingHasPrevious = hasPrevious;
            _pendingHasNext = hasNext;
            if (_controls is null) return;

            try
            {
                var hasTrack = snapshot.Track is not null;
                var transportState = new TransportStateKey(hasTrack, snapshot.State, hasPrevious, hasNext);
                if (_lastTransportState != transportState)
                {
                    _controls.ApplyTransportState(transportState);
                    _lastTransportState = transportState;
                }

                if (snapshot.Track is { } track)
                {
                    var metadata = new MetadataKey(track.Path, track.Title, track.DisplayArtist, track.DisplayAlbum);
                    if (_lastMetadata != metadata)
                    {
                        _controls.SetMusicMetadata(track.Title, track.DisplayArtist, track.DisplayAlbum);
                        _lastMetadata = metadata;
                    }
                }
                else if (_lastMetadata is not null)
                {
                    _controls.ClearMetadata();
                    _lastMetadata = null;
                }

                var now = _utcNow();
                var duration = snapshot.Duration < TimeSpan.Zero ? TimeSpan.Zero : snapshot.Duration;
                var position = snapshot.Position < TimeSpan.Zero
                    ? TimeSpan.Zero
                    : snapshot.Position > duration
                        ? duration
                        : snapshot.Position;

                if (ShouldUpdateTimeline(snapshot.State, position, duration, snapshot.Speed, now))
                {
                    _controls.UpdateTimeline(position, duration);
                    _lastTimelineState = snapshot.State;
                    _lastTimelinePosition = position;
                    _lastTimelineDuration = duration;
                    _lastTimelineUpdate = now;
                    _hasTimelineUpdate = true;
                }
            }
            catch (Exception exception)
            {
                Error = "Unable to update system media controls: " + exception.Message;
            }
        }
    }

    private bool ShouldUpdateTimeline(
        PlaybackState state,
        TimeSpan position,
        TimeSpan duration,
        double speed,
        DateTimeOffset now)
    {
        if (!_hasTimelineUpdate)
            return true;

        var durationChanged = duration != _lastTimelineDuration;
        var positionChanged = position != _lastTimelinePosition;
        if (!durationChanged && !positionChanged)
            return false;

        if (durationChanged || state != _lastTimelineState || state != PlaybackState.Playing)
            return true;

        if (position == TimeSpan.Zero || position < _lastTimelinePosition)
            return true;

        var elapsed = now - _lastTimelineUpdate;
        var effectiveSpeed = speed > 0 ? speed : 1.0;
        var expected = _lastTimelinePosition + TimeSpan.FromTicks((long)(elapsed.Ticks * effectiveSpeed));
        if ((position - expected).Duration() > TimelineSeekJumpTolerance)
            return true;

        return elapsed >= TimelineThrottleInterval;
    }

    private void ConfigureControls(IControlsAdapter controls)
    {
        controls.Initialize();
        controls.CommandRequested += OnAdapterCommandRequested;
    }

    private void OnAdapterCommandRequested(object? sender, MediaTransportCommandEventArgs args) =>
        CommandReceived?.Invoke(this, args);

    private void ResetCachedPresentationState()
    {
        _lastTransportState = null;
        _lastMetadata = null;
        _lastTimelineState = null;
        _lastTimelinePosition = TimeSpan.Zero;
        _lastTimelineDuration = TimeSpan.Zero;
        _lastTimelineUpdate = default;
        _hasTimelineUpdate = false;
    }

    public void Dispose()
    {
        IControlsAdapter? controls;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            controls = _controls;
            _controls = null;
            _pendingSnapshot = null;
            ResetCachedPresentationState();
        }

        if (controls is not null)
        {
            controls.CommandRequested -= OnAdapterCommandRequested;
            controls.DisableAndDetach();
        }
    }

    internal readonly record struct TransportStateKey(
        bool HasTrack,
        PlaybackState State,
        bool HasPrevious,
        bool HasNext);

    private sealed record MetadataKey(
        string Path,
        string Title,
        string Artist,
        string Album);

    internal interface IControlsAdapter
    {
        event EventHandler<MediaTransportCommandEventArgs>? CommandRequested;
        void Initialize();
        void ApplyTransportState(TransportStateKey state);
        void SetMusicMetadata(string title, string artist, string album);
        void ClearMetadata();
        void UpdateTimeline(TimeSpan position, TimeSpan duration);
        void DisableAndDetach();
    }

    private sealed class WinRtControlsAdapter(SystemMediaTransportControls controls) : IControlsAdapter
    {
        public event EventHandler<MediaTransportCommandEventArgs>? CommandRequested;

        public void Initialize()
        {
            controls.IsEnabled = false;
            controls.IsPlayEnabled = true;
            controls.IsPauseEnabled = true;
            controls.IsStopEnabled = true;
            controls.IsNextEnabled = true;
            controls.IsPreviousEnabled = true;
            controls.ButtonPressed += ControlsOnButtonPressed;
            controls.PlaybackPositionChangeRequested += ControlsOnPlaybackPositionChangeRequested;
        }

        public void ApplyTransportState(TransportStateKey state)
        {
            controls.IsEnabled = state.HasTrack;
            controls.IsPlayEnabled = state.HasTrack && state.State is not PlaybackState.Playing;
            controls.IsPauseEnabled = state.HasTrack && state.State is PlaybackState.Playing;
            controls.IsStopEnabled = state.HasTrack && state.State is not PlaybackState.Stopped;
            controls.IsPreviousEnabled = state.HasPrevious;
            controls.IsNextEnabled = state.HasNext;
            controls.PlaybackStatus = state.State switch
            {
                PlaybackState.Playing => MediaPlaybackStatus.Playing,
                PlaybackState.Paused => MediaPlaybackStatus.Paused,
                PlaybackState.Buffering => MediaPlaybackStatus.Changing,
                _ => MediaPlaybackStatus.Stopped
            };
        }

        public void SetMusicMetadata(string title, string artist, string album)
        {
            var updater = controls.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = title;
            updater.MusicProperties.Artist = artist;
            updater.MusicProperties.AlbumTitle = album;
            updater.Update();
        }

        public void ClearMetadata()
        {
            var updater = controls.DisplayUpdater;
            updater.ClearAll();
            updater.Update();
        }

        public void UpdateTimeline(TimeSpan position, TimeSpan duration)
        {
            controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = position,
                MaxSeekTime = duration,
                EndTime = duration
            });
        }

        public void DisableAndDetach()
        {
            controls.ButtonPressed -= ControlsOnButtonPressed;
            controls.PlaybackPositionChangeRequested -= ControlsOnPlaybackPositionChangeRequested;
            controls.IsEnabled = false;
        }

        private void ControlsOnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
        {
            var command = args.Button switch
            {
                SystemMediaTransportControlsButton.Play => MediaTransportCommand.Play,
                SystemMediaTransportControlsButton.Pause => MediaTransportCommand.Pause,
                SystemMediaTransportControlsButton.Stop => MediaTransportCommand.Stop,
                SystemMediaTransportControlsButton.Next => MediaTransportCommand.Next,
                SystemMediaTransportControlsButton.Previous => MediaTransportCommand.Previous,
                _ => (MediaTransportCommand?)null
            };
            if (command.HasValue)
                CommandRequested?.Invoke(this, new MediaTransportCommandEventArgs(command.Value));
        }

        private void ControlsOnPlaybackPositionChangeRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args) =>
            CommandRequested?.Invoke(this, new MediaTransportCommandEventArgs(MediaTransportCommand.Seek, args.RequestedPlaybackPosition));
    }

    [ComImport]
    [Guid("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface ISystemMediaTransportControlsInterop
    {
        [PreserveSig]
        int GetForWindow(nint appWindow, ref Guid interfaceId, out nint mediaTransportControl);
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, ref Guid interfaceId, out nint factory);

    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out nint value);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint value);
}
