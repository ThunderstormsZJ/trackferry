using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TrackFerry.CoreBridge.Audio;
using TrackFerry.CoreBridge.Data;
using TrackFerry.CoreBridge.Lyrics;
using TrackFerry.CoreBridge.Models;

namespace TrackFerry.CoreBridge.State;

/// <summary>
/// TrackFerry 单一播放状态源（严格遵循规划 §4）。
/// - 全部窗口（主窗、全屏沉浸页、迷你窗、桌面歌词、独立队列副窗、SMTC、托盘）只订阅此仓库
/// - 乐观更新 + 校正：播放/暂停/切歌立即反馈；拖动进度条只改 PreviewPosition；
///   松手提交 Seek 后锁定预览位并等待底层确认，超过 300ms 未确认则按底层真实时钟回退，彻底防弹回
/// - 进度始终由底层播放时钟快照推算，绝不靠 UI 定时器累加漂移
/// - 本机、小爱音箱、电视统一抽象为 <see cref="OutputTarget"/>
/// </summary>
public sealed partial class PlaybackStore : ObservableObject, IDisposable
{
    public const int SeekConfirmationTimeoutMs = 300;

    private readonly IAudioEngine _audioEngine;
    private readonly Func<DateTimeOffset> _utcNowProvider;
    private readonly ObservableCollection<TrackItem> _queue = [];
    private readonly ClientPlaybackQueue? _clientQueue = ClientPlaybackQueue.Open();

    private IMusicRepository _repository;
    private NetworkRouteManager _routeManager;
    private ITrackFerryApiClient? _apiClient;

    private bool _isUserScrubbing;
    private double _scrubPreviewSeconds;
    private bool _hasPendingSeek;
    private double _pendingSeekTargetSeconds;
    private ulong _expectedSeekGeneration;
    private DateTimeOffset _pendingSeekStartedUtc;
    private Action<Action>? _uiDispatcher;
    private float _volumeBeforeMute = 0.85f;
    private bool _disposed;

    // 切换查看远端设备时保存本机视角状态，切回本机时无损恢复
    private TrackItem? _savedLocalTrack;
    private List<TrackItem>? _savedLocalQueue;
    private int _savedLocalQueueIndex = -1;
    private bool _savedLocalPlaying;
    private double _savedLocalDuration;
    private DateTimeOffset _remoteSnapshotSyncedUtc;
    private double _remoteSnapshotBaseSeconds;
    private int _remoteRefreshBusy;
    private long _playRequestGeneration;
    private bool _engineStopped;

    [ObservableProperty] private TrackItem? _currentTrack;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isBuffering;
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private double _bufferedSeconds;
    [ObservableProperty] private float _volume = 0.85f;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private PlaybackMode _playbackMode = PlaybackMode.Sequential;
    [ObservableProperty] private int _currentQueueIndex = -1;
    [ObservableProperty] private OutputTarget _activeOutputTarget;
    [ObservableProperty] private LyricDocument? _currentLyrics;
    [ObservableProperty] private int _activeLyricLineIndex = -1;
    [ObservableProperty] private double _activeLyricLineProgress;
    [ObservableProperty] private string _statusBanner = string.Empty;
    [ObservableProperty] private string? _activePlaylistId;

    public ReadOnlyObservableCollection<TrackItem> Queue { get; }
    public IAudioEngine AudioEngine => _audioEngine;
    public IMusicRepository Repository => _repository;
    public NetworkRouteManager RouteManager => _routeManager;

    public bool IsUserScrubbing => _isUserScrubbing;
    public bool HasPendingSeek => _hasPendingSeek;
    public double DisplayedPositionSeconds =>
        _isUserScrubbing ? _scrubPreviewSeconds :
        _hasPendingSeek ? _pendingSeekTargetSeconds :
        PositionSeconds;

    public event EventHandler<TrackItem?>? CurrentTrackChanged;
    public event EventHandler<bool>? PlaybackStateChanged;

    public PlaybackStore(
        IAudioEngine audioEngine,
        IMusicRepository repository,
        NetworkRouteManager routeManager,
        ITrackFerryApiClient? apiClient = null,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _audioEngine = audioEngine;
        _repository = repository;
        _routeManager = routeManager;
        _apiClient = apiClient;
        _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);

        Queue = new ReadOnlyObservableCollection<TrackItem>(_queue);
        _activeOutputTarget = new OutputTarget(
            "local-desktop", "本机桌面 (WASAPI)", OutputTargetKind.LocalDesktop,
            "Windows 11 高解析音频引擎", true, true);

        _audioEngine.SetVolume(_volume);
        _audioEngine.TrackEnded += OnAudioEngineTrackEnded;
        if (_apiClient is not null) _apiClient.LiveFlowReceived += OnLiveFlowReceived;
    }

    public PlaybackStore(
        IAudioEngine audioEngine,
        IMusicRepository repository,
        NetworkRouteManager routeManager,
        Func<DateTimeOffset>? utcNowProvider)
        : this(audioEngine, repository, routeManager, null, utcNowProvider)
    {
    }

    public void SetUiDispatcher(Action<Action>? dispatcher)
    {
        _uiDispatcher = dispatcher;
    }

    private void RunOnUi(Action action)
    {
        var disp = _uiDispatcher;
        if (disp is null)
        {
            action();
            return;
        }
        disp(action);
    }

    public void SwitchRepository(IMusicRepository repository, NetworkRouteManager routeManager, ITrackFerryApiClient? apiClient = null)
    {
        if (!ReferenceEquals(_repository, repository))
        {
            Interlocked.Increment(ref _queueRequest);
            RunOnUi(() =>
            {
                if (_libraryQueue is not null) RetainCurrentQueueTrack();
                _savedLibraryQueue?.Dispose();
                _savedLibraryQueue = null;
            });
        }
        _repository = repository;
        _routeManager = routeManager;
        if (apiClient is not null && !ReferenceEquals(_apiClient, apiClient))
        {
            if (_apiClient is not null) _apiClient.LiveFlowReceived -= OnLiveFlowReceived;
            _apiClient = apiClient;
            _apiClient.LiveFlowReceived += OnLiveFlowReceived;
        }
    }

    private void OnLiveFlowReceived(object? sender, CommandFlowRecord rec)
    {
        if (ActiveOutputTarget.Kind == OutputTargetKind.LocalDesktop) return;
        if (!string.IsNullOrWhiteSpace(rec.DeviceId) &&
            !string.Equals(rec.DeviceId, ActiveOutputTarget.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _ = RefreshActiveRemoteSnapshotAsync(CancellationToken.None);
    }

    /// <summary>
    /// 使用指定曲目列表替换播放队列并从指定索引开始播放。
    /// </summary>
    public async Task PlayQueueAsync(
        IReadOnlyList<TrackItem> tracks,
        int startIndex = 0,
        string? sourcePlaylistId = null,
        TimeSpan? startPosition = null,
        CancellationToken ct = default)
    {
        if (tracks.Count == 0) return;

        var copy = tracks.ToList();
        var safeIndex = QueueRules.Start(copy.Count, startIndex);
        Interlocked.Increment(ref _queueRequest);
        await RunOnUiAsync(() =>
        {
            CloseLibraryQueue();
            ApplyExplicitQueue(copy, safeIndex);
            ActivePlaylistId = sourcePlaylistId;
            NotifyQueueChanged();
        }).ConfigureAwait(false);

        await PlayQueueIndexAsync(safeIndex, startPosition, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 仅预载队列、首曲元数据与歌词，保持暂停就绪（不自动发声，用户点击播放或按空格时再起播）。
    /// </summary>
    public async Task PrepareQueueAsync(
        IReadOnlyList<TrackItem> tracks,
        int startIndex = 0,
        string? sourcePlaylistId = null,
        CancellationToken ct = default)
    {
        if (tracks.Count == 0) return;

        var copy = tracks.ToList();
        var safeIndex = QueueRules.Start(copy.Count, startIndex);
        var track = copy[safeIndex];
        var myGen = Interlocked.Increment(ref _playRequestGeneration);
        Interlocked.Increment(ref _queueRequest);

        await RunOnUiAsync(() =>
        {
            CloseLibraryQueue();
            ApplyExplicitQueue(copy, safeIndex);
            ActivePlaylistId = sourcePlaylistId;
            CurrentTrack = track;
            DurationSeconds = Math.Max(1.0, track.Duration.TotalSeconds);
            PositionSeconds = 0.0;
            BufferedSeconds = 0.0;
            IsBuffering = false;
            IsPlaying = false;
            _engineStopped = true;
            _hasPendingSeek = false;
            CurrentLyrics = null;
            ActiveLyricLineIndex = -1;
            ActiveLyricLineProgress = 0;

            CurrentTrackChanged?.Invoke(this, track);
            PlaybackStateChanged?.Invoke(this, false);
            NotifyQueueChanged();
        }).ConfigureAwait(false);

        LyricDocument? lyrics = null;
        try
        {
            lyrics = await _repository.GetLyricsAsync(track.Id, ct).ConfigureAwait(false);
        }
        catch { }

        if (myGen != Volatile.Read(ref _playRequestGeneration)) return;

        RunOnUi(() =>
        {
            if (myGen != Volatile.Read(ref _playRequestGeneration)) return;
            CurrentLyrics = lyrics;
            UpdateLyricTracking(TimeSpan.Zero);
        });
    }

    /// <summary>
    /// 将曲目插入当前播放项的下一位。
    /// </summary>
    public void EnqueueNext(TrackItem track)
    {
        if (_libraryQueue is not null)
        {
            var index = QueueRules.InsertAfter(_libraryCount, _libraryIndex);
            EditLibraryQueue(queue => queue.Insert(index, track), _libraryIndex);
            return;
        }
        var insertAt = _clientQueue?.Insert(track, next: true) ?? QueueRules.InsertAfter(_queue.Count, CurrentQueueIndex);
        _queue.Insert(insertAt, track);
        NotifyQueueChanged();
    }

    /// <summary>
    /// 追加到队列末尾。
    /// </summary>
    public void EnqueueEnd(TrackItem track)
    {
        if (_libraryQueue is not null)
        {
            EditLibraryQueue(queue => queue.Insert(_libraryCount, track), _libraryIndex);
            return;
        }
        _queue.Insert(_clientQueue?.Insert(track, next: false) ?? _queue.Count, track);
        NotifyQueueChanged();
    }

    /// <summary>
    /// 拖拽重排队列曲目，并保持 CurrentQueueIndex 精准指向当前曲目。
    /// </summary>
    public void MoveQueueItem(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= _queue.Count || newIndex < 0 || newIndex >= _queue.Count || oldIndex == newIndex)
        {
            return;
        }

        if (_libraryQueue is not null)
        {
            var from = _libraryOffset + oldIndex;
            var to = _libraryOffset + newIndex;
            EditLibraryQueue(queue => queue.Move(from, to), QueueRules.Move(_libraryIndex, from, to));
            return;
        }
        var change = _clientQueue?.Move(oldIndex, newIndex);
        _queue.Move(oldIndex, change?.Position ?? newIndex);
        CurrentQueueIndex = change?.Current ?? QueueRules.Move(CurrentQueueIndex, oldIndex, newIndex);
        NotifyQueueChanged();
    }

    public void RemoveQueueItem(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        if (_libraryQueue is not null)
        {
            var absolute = _libraryOffset + index;
            EditLibraryQueue(queue => queue.Remove(absolute), QueueRules.Remove(_libraryCount, _libraryIndex, absolute));
            return;
        }
        CurrentQueueIndex = _clientQueue?.Remove(index).Current ?? QueueRules.Remove(_queue.Count, CurrentQueueIndex, index);
        _queue.RemoveAt(index);
        NotifyQueueChanged();
    }

    public async Task PlayQueueIndexAsync(int index, TimeSpan? startPosition = null, CancellationToken ct = default)
    {
        if (_libraryQueue is not null)
        {
            if (index >= 0 && index < _queue.Count)
                await PlayLibraryIndexAsync(_libraryOffset + index, startPosition, ct).ConfigureAwait(false);
            return;
        }

        TrackItem? track = null;
        IReadOnlyList<TrackItem>? queueSnapshot = null;
        await RunOnUiAsync(() =>
        {
            var selected = _clientQueue?.Select(index) ?? QueueRules.Select(_queue.Count, index);
            if (selected < 0) return;
            track = _queue[selected];
            if (ActiveOutputTarget.Kind != OutputTargetKind.LocalDesktop) queueSnapshot = _queue.ToList();
            CurrentQueueIndex = selected;
            NotifyQueueChanged();
        }).ConfigureAwait(false);
        if (track is not null) await PlayResolvedTrackAsync(track, queueSnapshot, index, startPosition, ct).ConfigureAwait(false);
    }

    private async Task PlayResolvedTrackAsync(
        TrackItem track, IReadOnlyList<TrackItem>? queueSnapshot, int index,
        TimeSpan? startPosition, CancellationToken ct)
    {
        var myGen = Interlocked.Increment(ref _playRequestGeneration);
        await RunOnUiAsync(() =>
        {
            if (myGen != Volatile.Read(ref _playRequestGeneration)) return;
            // 乐观更新界面状态（全部在 UI 线程安全执行）
            CurrentTrack = track;
            DurationSeconds = Math.Max(1.0, track.Duration.TotalSeconds);
            PositionSeconds = startPosition?.TotalSeconds ?? 0.0;
            BufferedSeconds = 0.0;
            IsBuffering = true;
            IsPlaying = true;
            _engineStopped = false;
            _hasPendingSeek = false;
            CurrentLyrics = null;
            ActiveLyricLineIndex = -1;
            ActiveLyricLineProgress = 0;

            CurrentTrackChanged?.Invoke(this, track);
            PlaybackStateChanged?.Invoke(this, true);
        }).ConfigureAwait(false);
        if (myGen != Volatile.Read(ref _playRequestGeneration)) return;

        // 并发拉取流地址与逐字歌词
        var quality = _routeManager.ResolveEffectiveQuality();
        var streamTask = _repository.ResolveStreamUriAsync(track, quality, ct);
        var lyricsTask = _repository.GetLyricsAsync(track.Id, ct);

        var streamUri = await streamTask.ConfigureAwait(false);
        if (myGen != Volatile.Read(ref _playRequestGeneration)) return;

        var target = ActiveOutputTarget;
        if (target.Kind == OutputTargetKind.LocalDesktop)
        {
            await _audioEngine.LoadTrackAsync(track, streamUri, gaplessPreload: false, ct).ConfigureAwait(false);
            if (myGen != Volatile.Read(ref _playRequestGeneration)) return;
            if (startPosition is { TotalSeconds: > 0.1 } pos)
            {
                await _audioEngine.SeekAsync(pos, ct).ConfigureAwait(false);
                if (myGen != Volatile.Read(ref _playRequestGeneration)) return;
            }
            await _audioEngine.PlayAsync(ct).ConfigureAwait(false);
            if (myGen != Volatile.Read(ref _playRequestGeneration)) return;
        }
        else
        {
            await _repository.HandoffToRemoteAsync(
                target.Kind,
                target.Id,
                queueSnapshot ?? new[] { track },
                queueSnapshot is null ? 0 : index,
                startPosition ?? TimeSpan.Zero,
                MapModeToApi(PlaybackMode),
                null,
                ActivePlaylistId,
                ct).ConfigureAwait(false);
            if (myGen != Volatile.Read(ref _playRequestGeneration)) return;
            RunOnUi(() => StatusBanner = $"已在「{target.Name}」接力播放");
        }

        LyricDocument? lyrics = null;
        try
        {
            lyrics = await lyricsTask.ConfigureAwait(false);
        }
        catch
        {
            lyrics = new LyricDocument(track.Id, true, false, 0, Array.Empty<LyricLine>());
        }

        if (myGen != Volatile.Read(ref _playRequestGeneration)) return;

        RunOnUi(() =>
        {
            if (myGen != Volatile.Read(ref _playRequestGeneration)) return;
            IsBuffering = false;
            CurrentLyrics = lyrics;
            UpdateLyricTracking(TimeSpan.FromSeconds(DisplayedPositionSeconds));
        });

        var plId = ActivePlaylistId;
        if (!string.IsNullOrEmpty(plId))
        {
            try
            {
                await _repository.SavePlaylistProgressAsync(
                    plId, track.Id, TimeSpan.FromSeconds(PositionSeconds), ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    /// <summary>
    /// 乐观切换播放/暂停，底层异常时自动回滚校正。
    /// </summary>
    private static bool IsTvOrCast(OutputTargetKind kind) =>
        kind is OutputTargetKind.AndroidTv or OutputTargetKind.DlnaRenderer;

    public RemotePlaybackSnapshotModel? ActiveRemoteSnapshot { get; private set; }

    public async Task StopAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _queueRequest);
        Interlocked.Increment(ref _playRequestGeneration);
        _engineStopped = true;
        RunOnUi(() =>
        {
            IsPlaying = false;
            PositionSeconds = 0;
            OnPropertyChanged(nameof(DisplayedPositionSeconds));
            PlaybackStateChanged?.Invoke(this, false);
        });
        try
        {
            if (ActiveOutputTarget.Kind == OutputTargetKind.LocalDesktop)
            {
                await _audioEngine.StopAsync(ct).ConfigureAwait(false);
            }
            else if (_apiClient is not null)
            {
                if (IsTvOrCast(ActiveOutputTarget.Kind))
                    await _apiClient.SendTvCommandAsync(ActiveOutputTarget.Id, "stop", null, null, ct).ConfigureAwait(false);
                else
                    await _apiClient.SendSpeakerControlAsync(ActiveOutputTarget.Id, "stop", null, ct).ConfigureAwait(false);
            }
        }
        catch { }
    }

    public async Task TogglePlayPauseAsync(CancellationToken ct = default)
    {
        if (CurrentTrack is null)
        {
            if (_libraryQueue is not null && _libraryCount > 0)
                await PlayLibraryIndexAsync(0, null, ct).ConfigureAwait(false);
            else if (_queue.Count > 0)
            {
                await PlayQueueIndexAsync(0, null, ct).ConfigureAwait(false);
            }
            return;
        }

        var targetState = !IsPlaying;
        var resumePos = PositionSeconds;
        var needReload = targetState && ActiveOutputTarget.Kind == OutputTargetKind.LocalDesktop &&
                         (_engineStopped || _audioEngine.ReadClockSnapshot().DurationSeconds <= 0.1);
        if (needReload && QueueTotalCount > 0)
        {
            await ReloadCurrentAsync(resumePos, ct).ConfigureAwait(false);
            return;
        }

        RunOnUi(() =>
        {
            IsPlaying = targetState;
            PlaybackStateChanged?.Invoke(this, targetState);
        });

        try
        {
            if (ActiveOutputTarget.Kind == OutputTargetKind.LocalDesktop)
            {
                if (targetState)
                {
                    await _audioEngine.PlayAsync(ct).ConfigureAwait(false);
                    var afterSnap = _audioEngine.ReadClockSnapshot();
                    if (afterSnap.IsPlaying == 0 && QueueTotalCount > 0)
                    {
                        await ReloadCurrentAsync(resumePos, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    await _audioEngine.PauseAsync(ct).ConfigureAwait(false);
                }
            }
            else if (_apiClient is not null)
            {
                var action = targetState ? "play" : "pause";
                if (IsTvOrCast(ActiveOutputTarget.Kind))
                    await _apiClient.SendTvCommandAsync(ActiveOutputTarget.Id, action, null, null, ct).ConfigureAwait(false);
                else
                    await _apiClient.SendSpeakerControlAsync(ActiveOutputTarget.Id, action, null, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            if (ActiveOutputTarget.Kind == OutputTargetKind.LocalDesktop)
            {
                var snap = _audioEngine.ReadClockSnapshot();
                RunOnUi(() =>
                {
                    IsPlaying = snap.IsPlaying != 0;
                    PlaybackStateChanged?.Invoke(this, IsPlaying);
                });
            }
        }
    }

    private Task ReloadCurrentAsync(double resumePos, CancellationToken ct)
    {
        TimeSpan? position = resumePos > 0.2 && resumePos < DurationSeconds - 1.0 ? TimeSpan.FromSeconds(resumePos) : null;
        return _libraryQueue is null
            ? PlayQueueIndexAsync(Math.Clamp(CurrentQueueIndex, 0, _queue.Count - 1), position, ct)
            : PlayLibraryIndexAsync(Math.Clamp(_libraryIndex, 0, _libraryCount - 1), position, ct);
    }

    public async Task NextAsync(CancellationToken ct = default, bool isManual = true)
    {
        if (ActiveOutputTarget.Kind != OutputTargetKind.LocalDesktop && _apiClient is not null)
        {
            if (IsTvOrCast(ActiveOutputTarget.Kind))
                await _apiClient.SendTvCommandAsync(ActiveOutputTarget.Id, "next", null, null, ct).ConfigureAwait(false);
            else
                await _apiClient.SendSpeakerControlAsync(ActiveOutputTarget.Id, "next", null, ct).ConfigureAwait(false);
            return;
        }

        if (QueueTotalCount == 0) return;
        var nextIndex = _libraryQueue is null && _clientQueue is not null
            ? _clientQueue.Navigate(PlaybackMode, previous: false, isManual)
            : QueueRules.Next(QueueTotalCount, _libraryQueue is null ? CurrentQueueIndex : _libraryIndex,
                PlaybackMode, isManual, _shuffleSeed);
        if (nextIndex < 0) await StopAsync(ct).ConfigureAwait(false);
        else if (_libraryQueue is not null)
            await PlayLibraryIndexAsync(nextIndex, null, ct, 1, PlaybackMode == PlaybackMode.RepeatAll,
                PlaybackMode == PlaybackMode.Shuffle ? _shuffleSeed : null).ConfigureAwait(false);
        else await PlayQueueIndexAsync(nextIndex, null, ct).ConfigureAwait(false);
    }

    public async Task PreviousAsync(CancellationToken ct = default)
    {
        if (ActiveOutputTarget.Kind != OutputTargetKind.LocalDesktop && _apiClient is not null)
        {
            if (IsTvOrCast(ActiveOutputTarget.Kind))
                await _apiClient.SendTvCommandAsync(ActiveOutputTarget.Id, "previous", null, null, ct).ConfigureAwait(false);
            else
                await _apiClient.SendSpeakerControlAsync(ActiveOutputTarget.Id, "previous", null, ct).ConfigureAwait(false);
            return;
        }

        if (QueueTotalCount == 0) return;

        if (DisplayedPositionSeconds > 5.0)
        {
            await CommitSeekAsync(TimeSpan.Zero, ct).ConfigureAwait(false);
            return;
        }

        var prevIndex = _libraryQueue is null && _clientQueue is not null
            ? _clientQueue.Navigate(PlaybackMode, previous: true, isManual: true)
            : QueueRules.Previous(QueueTotalCount, _libraryQueue is null ? CurrentQueueIndex : _libraryIndex);
        if (_libraryQueue is not null) await PlayLibraryIndexAsync(prevIndex, null, ct, -1, true).ConfigureAwait(false);
        else await PlayQueueIndexAsync(prevIndex, null, ct).ConfigureAwait(false);
    }

    public void CyclePlaybackMode()
    {
        PlaybackMode = QueueRules.Cycle(PlaybackMode);
    }

    /// <summary>
    /// 用户按下进度条开始拖动：仅更新预览位置，不影响底层时钟。
    /// </summary>
    public void BeginScrub(double previewSeconds)
    {
        _isUserScrubbing = true;
        _scrubPreviewSeconds = Math.Clamp(previewSeconds, 0, Math.Max(0, DurationSeconds));
        OnPropertyChanged(nameof(DisplayedPositionSeconds));
    }

    /// <summary>
    /// 拖动过程中更新预览位置。
    /// </summary>
    public void UpdateScrub(double previewSeconds)
    {
        if (!_isUserScrubbing) return;
        _scrubPreviewSeconds = Math.Clamp(previewSeconds, 0, Math.Max(0, DurationSeconds));
        OnPropertyChanged(nameof(DisplayedPositionSeconds));
    }

    /// <summary>
    /// 松手提交 Seek：立即乐观锁定目标位置并记录 300ms 确认窗口，防止进度条弹回再跳走。
    /// </summary>
    public async Task CommitSeekAsync(TimeSpan target, CancellationToken ct = default)
    {
        var clampedSec = Math.Clamp(target.TotalSeconds, 0, Math.Max(0, DurationSeconds));
        _isUserScrubbing = false;
        _hasPendingSeek = true;
        _pendingSeekTargetSeconds = clampedSec;
        _pendingSeekStartedUtc = _utcNowProvider();
        _expectedSeekGeneration = _audioEngine.ReadClockSnapshot().SeekGeneration + 1;

        PositionSeconds = clampedSec;
        OnPropertyChanged(nameof(DisplayedPositionSeconds));
        UpdateLyricTracking(TimeSpan.FromSeconds(clampedSec));

        try
        {
            if (ActiveOutputTarget.Kind != OutputTargetKind.LocalDesktop && _apiClient is not null)
            {
                if (IsTvOrCast(ActiveOutputTarget.Kind))
                {
                    await _apiClient.SendTvCommandAsync(ActiveOutputTarget.Id, "seek", null, (long)(clampedSec * 1000), ct).ConfigureAwait(false);
                    _remoteSnapshotBaseSeconds = clampedSec;
                    _remoteSnapshotSyncedUtc = _utcNowProvider();
                }
                else
                {
                    // 小爱音箱不支持进度拖拽，立即回退到远端真实位置并提示
                    var fallbackPos = ActiveRemoteSnapshot is not null
                        ? Math.Clamp(ActiveRemoteSnapshot.PositionMs / 1000.0, 0, Math.Max(0, DurationSeconds))
                        : _remoteSnapshotBaseSeconds;
                    PositionSeconds = fallbackPos;
                    StatusBanner = $"「{ActiveOutputTarget.Name}」不支持拖拽进度条";
                }
                _hasPendingSeek = false;
                OnPropertyChanged(nameof(DisplayedPositionSeconds));
                return;
            }

            var confirmedGen = await _audioEngine.SeekAsync(TimeSpan.FromSeconds(clampedSec), ct).ConfigureAwait(false);
            if (_hasPendingSeek && confirmedGen >= _expectedSeekGeneration)
            {
                RunOnUi(() =>
                {
                    _hasPendingSeek = false;
                    PositionSeconds = clampedSec;
                    OnPropertyChanged(nameof(DisplayedPositionSeconds));
                });
            }
        }
        catch
        {
            // 若底层拒绝 Seek，由下一次时钟同步或立即校正回退
            RunOnUi(SyncFromClock);
        }
    }

    public void SetVolume(float linearVolume)
    {
        var clamped = Math.Clamp(linearVolume, 0f, 1f);
        Volume = clamped;
        IsMuted = clamped <= 0.0001f;
        if (!IsMuted) _volumeBeforeMute = clamped;
        if (ActiveOutputTarget.Kind == OutputTargetKind.LocalDesktop)
        {
            _audioEngine.SetVolume(clamped);
        }
        else if (_apiClient is not null)
        {
            var volPct = (int)Math.Round(clamped * 100);
            if (IsTvOrCast(ActiveOutputTarget.Kind))
                _ = _apiClient.SendTvCommandAsync(ActiveOutputTarget.Id, "volume", volPct);
            else
                _ = _apiClient.SendSpeakerControlAsync(ActiveOutputTarget.Id, "volume", volPct);
        }
    }

    public void ToggleMute()
    {
        if (IsMuted)
        {
            SetVolume(Math.Max(0.15f, _volumeBeforeMute));
        }
        else
        {
            _volumeBeforeMute = Volume > 0.01f ? Volume : 0.5f;
            SetVolume(0f);
        }
    }

    /// <summary>
    /// 仅切换当前查看/操控的设备视角，严禁擅自暂停本机或推送歌曲。
    /// </summary>
    public Task SwitchOutputTargetAsync(OutputTarget target, CancellationToken ct = default)
        => SelectOutputTargetAsync(target, ct);

    public async Task SelectOutputTargetAsync(OutputTarget target, CancellationToken ct = default)
    {
        var wasLocal = ActiveOutputTarget.Kind == OutputTargetKind.LocalDesktop;
        if (wasLocal && target.Kind != OutputTargetKind.LocalDesktop)
        {
            _savedLocalTrack = CurrentTrack;
            _savedLocalQueue = _queue.ToList();
            _savedLocalQueueIndex = CurrentQueueIndex;
            _savedLocalPlaying = IsPlaying;
            _savedLocalDuration = DurationSeconds;
            _savedLibraryQueue?.Dispose();
            _savedLibraryQueue = _libraryQueue;
            _savedLibraryOffset = _libraryOffset;
            _savedLibraryIndex = _libraryIndex;
            _savedLibraryCount = _libraryCount;
            _savedShuffleSeed = _shuffleSeed;
            _libraryQueue = null;
            CloseLibraryQueue();
            Interlocked.Increment(ref _queueRequest);
        }

        ActiveOutputTarget = target;
        if (target.Kind == OutputTargetKind.LocalDesktop)
        {
            ActiveRemoteSnapshot = null;
            if (!wasLocal && _savedLocalQueue is not null)
            {
                CloseLibraryQueue();
                _libraryQueue = _savedLibraryQueue;
                _savedLibraryQueue = null;
                _libraryCount = _savedLibraryCount;
                _libraryOffset = _savedLibraryOffset;
                _libraryIndex = _savedLibraryIndex;
                _shuffleSeed = _savedShuffleSeed;
                if (_libraryQueue is null) ApplyExplicitQueue(_savedLocalQueue, _savedLocalQueueIndex);
                else ApplyLibraryPage(new(_libraryCount, _libraryOffset, _savedLocalQueue));
                CurrentTrack = _savedLocalTrack;
                IsPlaying = _savedLocalPlaying;
                DurationSeconds = _savedLocalDuration;
                CurrentTrackChanged?.Invoke(this, CurrentTrack);
                PlaybackStateChanged?.Invoke(this, IsPlaying);
                NotifyQueueChanged();
            }
            StatusBanner = "已切回本机桌面视角";
            SyncFromClock();
            return;
        }

        StatusBanner = $"正在查看「{target.Name}」（未推歌）";
        await RefreshActiveRemoteSnapshotAsync(ct).ConfigureAwait(false);
    }

    public async Task RefreshActiveRemoteSnapshotAsync(CancellationToken ct = default)
    {
        var target = ActiveOutputTarget;
        if (target.Kind == OutputTargetKind.LocalDesktop || _apiClient is null) return;
        if (Interlocked.Exchange(ref _remoteRefreshBusy, 1) == 1) return;
        try
        {
            var snap = await _apiClient.GetRemotePlaybackSnapshotAsync(target.Kind, target.Id, ct).ConfigureAwait(false);
            if (ActiveOutputTarget.Id != target.Id || ActiveOutputTarget.Kind != target.Kind) return;

            // S1：通过 UI 线程派发器统一更新 ObservableCollection 与 ObservableProperty，杜绝 WinUI 3 RPC_E_WRONG_THREAD 崩溃
            RunOnUi(() =>
            {
                if (ActiveOutputTarget.Id != target.Id || ActiveOutputTarget.Kind != target.Kind) return;
                ActiveRemoteSnapshot = snap;
                if (snap is null) return;

                Volume = Math.Clamp(snap.Volume / 100f, 0f, 1f);
                IsPlaying = snap.IsPlaying;
                PlaybackStateChanged?.Invoke(this, snap.IsPlaying);

                var durSec = snap.DurationMs > 0 ? snap.DurationMs / 1000.0 : 0;
                var posSec = snap.PositionMs > 0 ? snap.PositionMs / 1000.0 : 0;
                if (durSec > 0) DurationSeconds = durSec;
                PositionSeconds = posSec;
                _remoteSnapshotBaseSeconds = posSec;
                _remoteSnapshotSyncedUtc = _utcNowProvider();
                OnPropertyChanged(nameof(DisplayedPositionSeconds));

                if (snap.Queue.Count > 0)
                {
                    var matchIdx = snap.Queue.ToList().FindIndex(t =>
                        !string.IsNullOrWhiteSpace(snap.Title) &&
                        string.Equals(t.Title, snap.Title, StringComparison.OrdinalIgnoreCase));
                    CloseLibraryQueue();
                    ApplyExplicitQueue(snap.Queue, matchIdx >= 0 ? matchIdx : 0);
                    CurrentTrack = _queue[CurrentQueueIndex];
                    CurrentTrackChanged?.Invoke(this, CurrentTrack);
                }
                else if (!string.IsNullOrWhiteSpace(snap.Title))
                {
                    var remoteTrack = new TrackItem(
                        $"remote:{target.Id}:{snap.Title}",
                        snap.Title,
                        "remote",
                        string.IsNullOrWhiteSpace(snap.Artist) ? target.Name : snap.Artist,
                        "remote",
                        target.Name,
                        TimeSpan.FromMilliseconds(Math.Max(0, snap.DurationMs)),
                        "STREAM",
                        44100, 16, 0, null, 0, 0, false, false, false, "远端", "");
                    CurrentTrack = remoteTrack;
                    CurrentTrackChanged?.Invoke(this, CurrentTrack);
                }

                if (snap.Active)
                {
                    var songDesc = string.IsNullOrWhiteSpace(snap.Title) ? "远端队列" : $"{snap.Title} - {snap.Artist}";
                    StatusBanner = $"正在查看「{target.Name}」· {(snap.IsPlaying ? "播放中" : "暂停")}：{songDesc}";
                }
                else
                {
                    StatusBanner = $"正在查看「{target.Name}」· 当前空闲";
                }
            });
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _remoteRefreshBusy, 0);
        }
    }

    /// <summary>
    /// 显式将当前曲目与队列接力推送到指定输出目标（本机 / 小爱音箱 / Android TV / DLNA）。
    /// </summary>
    public async Task<bool> HandoffCurrentToTargetAsync(OutputTarget target, CancellationToken ct = default)
    {
        var previous = ActiveOutputTarget;
        ActiveOutputTarget = target;
        if (CurrentTrack is null) return false;

        if (target.Kind == OutputTargetKind.LocalDesktop)
        {
            StatusBanner = "已切回本机高解析输出";
            if (previous.Kind != OutputTargetKind.LocalDesktop)
            {
                // T5：切回本机播放时主动暂停原远端音箱/电视，杜绝电脑与音箱同时出声
                if (_apiClient is not null)
                {
                    try
                    {
                        if (IsTvOrCast(previous.Kind))
                            await _apiClient.SendTvCommandAsync(previous.Id, "pause", null, null, ct).ConfigureAwait(false);
                        else
                            await _apiClient.SendSpeakerControlAsync(previous.Id, "pause", null, ct).ConfigureAwait(false);
                    }
                    catch { }
                }

                if (IsPlaying)
                {
                    var uri = await _repository.ResolveStreamUriAsync(CurrentTrack, _routeManager.ResolveEffectiveQuality(), ct).ConfigureAwait(false);
                    await _audioEngine.LoadTrackAsync(CurrentTrack, uri, false, ct).ConfigureAwait(false);
                    await _audioEngine.SeekAsync(TimeSpan.FromSeconds(DisplayedPositionSeconds), ct).ConfigureAwait(false);
                    await _audioEngine.PlayAsync(ct).ConfigureAwait(false);
                }
            }
            return true;
        }

        await _audioEngine.PauseAsync(ct).ConfigureAwait(false);
        IReadOnlyList<TrackItem> queue = _queue.Count > 0 ? _queue.ToList() : new[] { CurrentTrack };
        var idx = _queue.Count > 0 ? Math.Clamp(CurrentQueueIndex, 0, _queue.Count - 1) : 0;
        if (_libraryQueue is { } library && _libraryIndex >= 0)
        {
            var current = _libraryIndex;
            var page = await Task.Run(() => library.Read(current, HandoffPageSize), ct).ConfigureAwait(false);
            queue = page.Rows.OfType<TrackItem>().ToArray();
            idx = 0;
        }
        var ok = await _repository.HandoffToRemoteAsync(
            target.Kind, target.Id, queue, idx, TimeSpan.FromSeconds(DisplayedPositionSeconds),
            MapModeToApi(PlaybackMode), null, ActivePlaylistId, ct).ConfigureAwait(false);
        StatusBanner = ok ? $"已接力推送至「{target.Name}」" : $"推送至「{target.Name}」失败";
        return ok;
    }

    /// <summary>
    /// 显式推送单曲或整张歌单/专辑队列到任意远端设备（音箱 / 电视 / DLNA）。
    /// </summary>
    public async Task<bool> PushQueueToTargetAsync(OutputTarget target, IReadOnlyList<TrackItem> tracks, int startIndex = 0, string? listName = null, string? playlistId = null, CancellationToken ct = default)
    {
        if (tracks.Count == 0) return false;
        if (target.Kind == OutputTargetKind.LocalDesktop)
        {
            ActiveOutputTarget = target;
            await PlayQueueAsync(tracks, startIndex, playlistId, null, ct).ConfigureAwait(false);
            return true;
        }
        var ok = await _repository.HandoffToRemoteAsync(
            target.Kind, target.Id, tracks, Math.Clamp(startIndex, 0, tracks.Count - 1),
            TimeSpan.Zero, MapModeToApi(PlaybackMode), listName, playlistId, ct).ConfigureAwait(false);
        StatusBanner = ok ? $"已推送到「{target.Name}」" : $"推送到「{target.Name}」失败";
        return ok;
    }

    private static string MapModeToApi(PlaybackMode mode) => mode switch
    {
        PlaybackMode.RepeatAll => "loop",
        PlaybackMode.Shuffle => "shuffle",
        PlaybackMode.RepeatOne => "one",
        _ => "order"
    };

    public async Task ToggleCurrentFavoriteAsync(CancellationToken ct = default)
    {
        var track = CurrentTrack;
        if (track is null) return;
        var next = await _repository.ToggleFavoriteAsync(track.Id, ct).ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (CurrentTrack is null || CurrentTrack.Id != track.Id) return;
            CurrentTrack = CurrentTrack with { IsFavorite = next };
            if (CurrentQueueIndex >= 0 && CurrentQueueIndex < _queue.Count && _queue[CurrentQueueIndex].Id == CurrentTrack.Id)
            {
                _queue[CurrentQueueIndex] = CurrentTrack;
            }
        });
    }

    public async Task AdjustLyricOffsetAsync(int deltaMs, CancellationToken ct = default)
    {
        var lyrics = CurrentLyrics;
        var track = CurrentTrack;
        if (lyrics is null || track is null) return;
        var nextOffset = Math.Clamp(lyrics.OffsetMs + deltaMs, -60000, 60000);
        RunOnUi(() =>
        {
            if (CurrentLyrics is not null)
            {
                CurrentLyrics = CurrentLyrics with { OffsetMs = nextOffset };
                UpdateLyricTracking(TimeSpan.FromSeconds(DisplayedPositionSeconds));
            }
        });
        await _repository.SaveLyricOffsetAsync(track.Id, nextOffset, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 从底层音频时钟拉取快照并同步进度、Seek 300ms 确认/回退以及逐字歌词进度。
    /// 由 UI 帧周期或轻量调度器调用，不自行累加时间，杜绝漂移。
    /// </summary>
    public void SyncFromClock()
    {
        if (ActiveOutputTarget.Kind != OutputTargetKind.LocalDesktop)
        {
            var elapsed = (_utcNowProvider() - _remoteSnapshotSyncedUtc).TotalSeconds;
            if (IsPlaying && !_isUserScrubbing && !_hasPendingSeek && elapsed >= 0 && elapsed < 3600)
            {
                var nextPos = _remoteSnapshotBaseSeconds + elapsed;
                if (DurationSeconds > 0.5) nextPos = Math.Min(nextPos, DurationSeconds);
                PositionSeconds = nextPos;
                OnPropertyChanged(nameof(DisplayedPositionSeconds));
            }
            if (elapsed >= 6.0 && _remoteSnapshotSyncedUtc != default)
            {
                _ = RefreshActiveRemoteSnapshotAsync(CancellationToken.None);
            }
            return;
        }

        var snap = _audioEngine.ReadClockSnapshot();
        BufferedSeconds = snap.BufferedSeconds;
        if (snap.DurationSeconds > 0.5)
        {
            DurationSeconds = snap.DurationSeconds;
        }

        if (_hasPendingSeek)
        {
            var elapsedMs = (_utcNowProvider() - _pendingSeekStartedUtc).TotalMilliseconds;
            var confirmedByGen = snap.SeekGeneration >= _expectedSeekGeneration;
            var confirmedByPos = Math.Abs(snap.PositionSeconds - _pendingSeekTargetSeconds) <= 0.35;

            if (confirmedByGen || confirmedByPos)
            {
                _hasPendingSeek = false;
                PositionSeconds = snap.PositionSeconds;
            }
            else if (elapsedMs >= SeekConfirmationTimeoutMs)
            {
                // 超过 300ms 底层仍未确认，按底层真实位置回退，不出现先跳回再跳走的鬼畜感
                _hasPendingSeek = false;
                PositionSeconds = snap.PositionSeconds;
            }
        }
        else if (!_isUserScrubbing)
        {
            PositionSeconds = snap.PositionSeconds;
        }

        OnPropertyChanged(nameof(DisplayedPositionSeconds));
        UpdateLyricTracking(TimeSpan.FromSeconds(DisplayedPositionSeconds));
    }

    private void UpdateLyricTracking(TimeSpan position)
    {
        if (CurrentLyrics is null || CurrentLyrics.Lines.Count == 0)
        {
            ActiveLyricLineIndex = -1;
            ActiveLyricLineProgress = 0;
            return;
        }

        var idx = LrcParser.FindActiveLineIndex(CurrentLyrics, position);
        ActiveLyricLineIndex = idx;
        if (idx >= 0 && idx < CurrentLyrics.Lines.Count)
        {
            ActiveLyricLineProgress = LrcParser.ComputeLineProgress(
                CurrentLyrics.Lines[idx], position, CurrentLyrics.OffsetMs);
        }
        else
        {
            ActiveLyricLineProgress = 0;
        }
    }

    private async void OnAudioEngineTrackEnded(object? sender, EventArgs e)
    {
        try
        {
            if (ActiveOutputTarget.Kind == OutputTargetKind.LocalDesktop)
            {
                await NextAsync(CancellationToken.None, isManual: false).ConfigureAwait(false);
            }
            else
            {
                // S2：当前仅在查看远端设备视角，本机曲终只能静默推进本机队列，严禁向远端音箱/电视发 next 指令
                await AdvanceBackgroundLocalTrackAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // 忽略后台自动切歌异常
        }
    }

    private async Task AdvanceBackgroundLocalTrackAsync(CancellationToken ct)
    {
        var localQueue = _savedLocalQueue;
        var library = _savedLibraryQueue;
        var count = library is null ? localQueue?.Count ?? 0 : _savedLibraryCount;
        var current = library is null ? _savedLocalQueueIndex : _savedLibraryIndex;
        var nextIdx = QueueRules.Next(count, current, PlaybackMode, false, _savedShuffleSeed);
        if (nextIdx < 0)
        {
            await _audioEngine.StopAsync(ct).ConfigureAwait(false);
            _savedLocalPlaying = false;
            return;
        }

        TrackItem? nextTrack = null;
        if (library is not null)
        {
            var mode = PlaybackMode;
            var selection = await Task.Run(() => library.Select(nextIdx, QueuePageSize, 1,
                mode == PlaybackMode.RepeatAll, mode == PlaybackMode.Shuffle ? _savedShuffleSeed : null), ct).ConfigureAwait(false);
            if (!ReferenceEquals(library, _savedLibraryQueue)) return;
            if (selection is not null)
            {
                nextTrack = selection.Track;
                _savedLocalQueue = selection.Page.Rows.Select(track => track ?? UnavailableTrack).ToList();
                _savedLibraryOffset = selection.Page.Offset;
                _savedLibraryIndex = selection.Index;
                _savedLocalQueueIndex = selection.Index - selection.Page.Offset;
            }
        }
        else if (localQueue is not null)
        {
            nextTrack = localQueue[nextIdx];
            _savedLocalQueueIndex = nextIdx;
        }
        if (nextTrack is null)
        {
            await _audioEngine.StopAsync(ct).ConfigureAwait(false);
            _savedLocalPlaying = false;
            return;
        }

        _savedLocalTrack = nextTrack;
        _savedLocalDuration = nextTrack.Duration.TotalSeconds;
        _savedLocalPlaying = true;

        var streamUri = await _repository.ResolveStreamUriAsync(nextTrack, _routeManager.ResolveEffectiveQuality(), ct).ConfigureAwait(false);
        await _audioEngine.LoadTrackAsync(nextTrack, streamUri, gaplessPreload: false, ct).ConfigureAwait(false);
        await _audioEngine.PlayAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clientQueue?.Dispose();
        CloseLibraryQueue();
        _savedLibraryQueue?.Dispose();
        _savedLibraryQueue = null;
        _audioEngine.TrackEnded -= OnAudioEngineTrackEnded;
        if (_apiClient is not null) _apiClient.LiveFlowReceived -= OnLiveFlowReceived;
    }
}
