package com.trackferry.nativeapp.player

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.annotation.OptIn
import androidx.core.content.ContextCompat
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.session.MediaController
import androidx.media3.session.SessionToken
import com.google.common.util.concurrent.ListenableFuture
import com.trackferry.nativeapp.data.AudioCacheManager
import com.trackferry.nativeapp.data.NetworkRepository
import com.trackferry.nativeapp.data.SandboxAudioGenerator
import com.trackferry.nativeapp.data.SwitchingRepository
import com.trackferry.nativeapp.data.TrackFerryRepository
import com.trackferry.nativeapp.model.OutputKind
import com.trackferry.nativeapp.model.OutputTarget
import com.trackferry.nativeapp.model.PlayMode
import com.trackferry.nativeapp.model.QualityTier
import com.trackferry.nativeapp.model.Track
import com.trackferry.nativeapp.widget.TrackFerryWidgetUpdater
import com.trackferry.nativeapp.widget.WidgetPlaybackState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.drop
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import okhttp3.OkHttpClient

/**
 * 统一播放控制器：
 * - 首帧 0ms 零阻塞：命中 `AudioCacheManager` 本地缓存秒开，未命中走带 Bearer Token 的流媒体；
 * - 优先使用 `AudioDspController` 真实 `Visualizer` FFT 32 段频谱，失败自动静默回退到音频包络；
 * - 支持切歌平滑 Crossfade（0–6s）、ReplayGain 音量归一化、睡眠定时器（最后 3 秒平滑渐弱暂停）；
 * - 自动将实时播放态与当前歌词同步至 Glance 桌面小组件。
 */
@OptIn(UnstableApi::class)
class PlaybackController(
    private val context: Context,
    val store: PlaybackStore,
    val dsp: AudioDspController,
    private val repository: TrackFerryRepository,
    private val audioGenerator: SandboxAudioGenerator,
    private val audioCacheManager: AudioCacheManager? = null,
    private val okHttpClient: OkHttpClient? = null,
    private val tokenProvider: (() -> String)? = null,
) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    private var player: ExoPlayer? = null
    private var loadJob: Job? = null
    private var driftJob: Job? = null
    private var clockJob: Job? = null
    private var remoteSyncJob: Job? = null
    private var activeTrackId: String? = null
    private var activeQualityKey: String = QualityTier.Original.key
    private var activePlaylistId: String? = null
    private var activePlaylistSessionMs: Long = 0L
    private var lastProgressReportWallMs: Long = 0L
    private var isUsingSandboxSynth: Boolean = false
    private var isForeground: Boolean = true
    private var serviceStarted: Boolean = false
    private var controllerFuture: ListenableFuture<MediaController>? = null
    private var lastWidgetPushMs: Long = 0L

    private val playerListener = object : Player.Listener {
        override fun onIsPlayingChanged(isPlaying: Boolean) {
            if (store.state.value.outputTargetId != "local") return
            // 真正开始出声即刻结束取流等待态（1:1 对齐 Web here.ts playing 事件）
            if (isPlaying) {
                store.setBuffering(false)
            }
            // 仅校准时钟锚点与真实起播态；缓冲/切歌瞬态的 isPlaying=false 不覆盖播放意图，真实暂停由 onPlayWhenReadyChanged 驱动
            store.reconcileClock(
                actualPositionMs = currentScaledPositionMs(),
                isPlaying = if (isPlaying) true else null,
            )
            pushWidgetState(force = true)
        }

        override fun onPlayWhenReadyChanged(playWhenReady: Boolean, reason: Int) {
            if (store.state.value.outputTargetId != "local") return
            // 耳机拔出、音频焦点丢失或锁屏/通知栏切播控时，同步取消加载并校正 UI 播放态
            if (!playWhenReady) {
                loadJob?.cancel()
                store.setBuffering(false)
            }
            store.reconcileClock(
                actualPositionMs = currentScaledPositionMs(),
                isPlaying = playWhenReady,
            )
            pushWidgetState(force = true)
        }

        override fun onPlaybackStateChanged(playbackState: Int) {
            if (store.state.value.outputTargetId != "local") return
            when (playbackState) {
                Player.STATE_BUFFERING -> store.setBuffering(true)
                Player.STATE_READY -> {
                    if (player?.isPlaying == true || player?.playWhenReady == false) {
                        store.setBuffering(false)
                    }
                }
                Player.STATE_IDLE, Player.STATE_ENDED -> store.setBuffering(false)
            }
            if (playbackState == Player.STATE_ENDED) {
                handleTrackEnded()
            }
        }

        override fun onPlayerError(error: androidx.media3.common.PlaybackException) {
            if (store.state.value.outputTargetId != "local") return
            store.setBuffering(false)
            store.reconcileClock(currentScaledPositionMs(), isPlaying = false)
            store.setErrorMessage("播放失败：${error.localizedMessage ?: error.errorCodeName}")
            pushWidgetState(force = true)
        }

        override fun onAudioSessionIdChanged(audioSessionId: Int) {
            if (audioSessionId > 0) {
                dsp.attachToSession(audioSessionId)
            }
        }
    }

    init {
        scope.launch {
            repository.library.collect { lib ->
                store.syncTrackMetadata(lib.tracks)
            }
        }
        scope.launch {
            store.state
                .map { it.qualityTier }
                .distinctUntilChanged()
                .drop(1)
                .collect { tier ->
                    onQualityTierChanged(tier)
                }
        }
        scope.launch {
            store.state
                .map { it.outputTargetId }
                .distinctUntilChanged()
                .collect { targetId ->
                    restartRemoteObserver(targetId)
                }
        }
        startClockLoop()
        pushWidgetState(force = true)
    }

    private fun restartRemoteObserver(targetId: String) {
        remoteSyncJob?.cancel()
        remoteSyncJob = null
        if (targetId == "local") {
            store.clearRemotePlaybackMeta()
            return
        }
        val netRepo = activeNetworkRepository() ?: return
        netRepo.liveClient.ensureRunning()
        remoteSyncJob = scope.launch {
            // 1. 监听 /api/live SSE 实时推送：跟随远程音箱播放/暂停、估算进度与切歌
            launch {
                netRepo.liveState.collect { snap ->
                    if (store.state.value.outputTargetId != targetId) return@collect
                    val flow = snap.onDeck(targetId) ?: return@collect
                    applyRemoteLiveFlow(netRepo, snap, flow)
                }
            }
            // 2. 定期拉取 /api/devices/{id}/control，同步音箱真实音量、播放方式与服务器队列总数（如 501 首）
            while (true) {
                if (store.state.value.outputTargetId != targetId) break
                val target = repository.outputTargets.value.firstOrNull { it.id == targetId }
                if (target?.kind == OutputKind.XiaoAi) {
                    netRepo.fetchSpeakerControlState(targetId).onSuccess { ctl ->
                        if (store.state.value.outputTargetId != targetId) return@onSuccess
                        ctl.volume?.let { v -> store.setVolume((v.coerceIn(0, 100) / 100f)) }
                        when (ctl.mode) {
                            "order" -> store.setPlayMode(PlayMode.Sequential)
                            "loop" -> store.setPlayMode(PlayMode.Loop)
                            "one" -> store.setPlayMode(PlayMode.RepeatOne)
                            "shuffle" -> store.setPlayMode(PlayMode.Shuffle)
                        }
                        store.updateRemotePlaybackMeta(
                            queueCount = ctl.queueCount,
                            listName = ctl.queueListName,
                        )
                        if (ctl.state == "playing" && !store.state.value.isPlaying) {
                            store.reconcileClock(store.currentPositionMs(), isPlaying = true)
                            store.setBuffering(false)
                        } else if (ctl.state == "paused" && store.state.value.isPlaying) {
                            store.reconcileClock(store.currentPositionMs(), isPlaying = false)
                            store.setBuffering(false)
                        }
                    }
                }
                delay(6_000L)
            }
        }
    }

    private suspend fun applyRemoteLiveFlow(
        netRepo: NetworkRepository,
        snap: com.trackferry.nativeapp.network.LiveSnapshot,
        flow: com.trackferry.nativeapp.network.LiveFlow,
    ) {
        val phase = flow.phase
        val remotePlaying = phase == "playing"
        val remoteBuffering = phase == "resuming" || (phase.isBlank() && flow.outcome == "running")
        flow.volume?.let { v -> store.setVolume(v.coerceIn(0, 100) / 100f) }
        store.updateRemotePlaybackMeta(phase = phase)
        store.setBuffering(remoteBuffering)

        // 若音箱已切到另一首歌，自动把当前展示曲目同步为音箱正在放的歌
        val cur = store.state.value.currentTrack
        val remoteId = when {
            flow.trackId > 0L -> flow.trackId.toString()
            flow.onlineKey.isNotBlank() -> flow.onlineKey.removePrefix("online:")
            else -> ""
        }
        val curCleanId = cur?.id?.removePrefix("online:").orEmpty()
        if (flow.title.isNotBlank() && ((remoteId.isNotBlank() && remoteId != curCleanId) || cur == null || cur.title != flow.title)) {
            val libMatch = if (flow.trackId > 0L) {
                repository.library.value.tracks.firstOrNull { it.id == flow.trackId.toString() }
            } else null
            val resolvedTrack = libMatch ?: run {
                val srcKey = flow.source.ifBlank {
                    if (flow.onlineKey.contains(':')) flow.onlineKey.substringBefore(':') else "library"
                }
                val coverUrl = netRepo.resolveCoverUrlForLive(flow.cover)
                val draftTrack = Track(
                    id = remoteId.ifBlank { "remote-${flow.id}" },
                    title = flow.title,
                    artist = flow.artist,
                    artistId = "",
                    album = flow.album,
                    albumId = "",
                    durationMs = flow.durationMs.takeIf { it > 0L } ?: 180_000L,
                    coverUrl = coverUrl,
                    artwork = com.trackferry.nativeapp.network.ClientApiService.paletteForSeed("${flow.title}-${flow.artist}"),
                    sourcePlatform = com.trackferry.nativeapp.core.SourceCatalog.sourceDisplayName(srcKey, flow.origin).ifBlank { "曲库" },
                    sourceKey = srcKey,
                    origin = flow.origin,
                )
                netRepo.ensurePlayableTrack(draftTrack, store.state.value.qualityTier.key)
            }
            store.setQueue(listOf(resolvedTrack), 0, autoPlay = remotePlaying)
        }

        if (phase.isNotBlank()) {
            val estPos = snap.estimatedPositionMs(flow)
            val dur = flow.durationMs.takeIf { it > 0L }
            store.reconcileClock(
                actualPositionMs = estPos,
                actualDurationMs = dur,
                isPlaying = remotePlaying,
            )
        }
    }

    fun wakeRemoteSpeaker() {
        val target = activeRemoteTarget() ?: return
        if (target.kind != OutputKind.XiaoAi) return
        val netRepo = activeNetworkRepository() ?: return
        scope.launch {
            netRepo.sendRemoteControl(target, "wake").onSuccess {
                store.setErrorMessage("已唤醒，直接说话就行")
            }.onFailure { err ->
                store.setErrorMessage(err.message ?: "唤醒 ${target.name} 失败")
            }
        }
    }

    fun stopRemoteSpeaker() {
        val target = activeRemoteTarget() ?: return
        if (target.kind != OutputKind.XiaoAi) return
        val netRepo = activeNetworkRepository() ?: return
        scope.launch {
            netRepo.sendRemoteControl(target, "stop").onSuccess {
                store.reconcileClock(0L, isPlaying = false)
                store.setBuffering(false)
                store.clearRemotePlaybackMeta()
            }.onFailure { err ->
                store.setErrorMessage(err.message ?: "停止 ${target.name} 失败")
            }
        }
    }

    private fun onQualityTierChanged(tier: QualityTier) {
        val s = store.state.value
        val track = s.currentTrack ?: return
        if (tier.key == activeQualityKey) return
        activeQualityKey = tier.key
        // 正式模式存在流地址且正在本机播放时，按新档位立即重建流 URL 并在当前位置无缝续播
        if (!track.streamUrl.isNullOrBlank() && s.outputTargetId == "local" && (s.isPlaying || activeTrackId == track.id)) {
            val pos = store.currentPositionMs()
            val shouldPlay = s.isPlaying
            prepareAndPlay(track, startFromMs = pos, autoPlay = shouldPlay)
        }
    }

    private fun resolveStreamUrlForQuality(rawUrl: String, qualityKey: String): String {
        val cleanQuality = qualityKey.ifBlank { "original" }
        return if (rawUrl.contains("quality=")) {
            rawUrl.replace(Regex("([?&])quality=[^&]*"), "$1quality=$cleanQuality")
        } else if (rawUrl.contains("/api/client/v1/stream/")) {
            val sep = if (rawUrl.contains("?")) "&" else "?"
            "$rawUrl${sep}quality=$cleanQuality"
        } else {
            rawUrl
        }
    }

    /**
     * 供 `TrackFerryPlaybackService` 复用全进程唯一的 `ExoPlayer` 实例，
     * 彻底避免 Controller 与 Service 各自建实例导致的幽灵声道无法暂停问题。
     */
    internal fun getOrCreatePlayer(): ExoPlayer = ensurePlayer()

    internal fun onServiceDestroyed() {
        serviceStarted = false
        controllerFuture = null
    }

    /** 供锁屏 / 通知栏 / 蓝牙耳机通过 MediaSession 直接触发恢复播放（与 App 内按钮同源）。 */
    internal fun playFromSession() {
        val s = store.state.value
        val track = s.currentTrack ?: return
        store.setOptimisticPlaying(true)
        if (s.outputTargetId != "local" && !isSandboxMode()) {
            dispatchRemoteControl("play")
            pushWidgetState(force = true)
            return
        }
        val curExo = player
        if (activeTrackId != track.id || curExo == null || curExo.mediaItemCount == 0) {
            prepareAndPlay(track, startFromMs = store.currentPositionMs())
        } else {
            applyEffectiveVolume()
            curExo.play()
        }
        pushWidgetState(force = true)
    }

    /** 供锁屏 / 通知栏 / 蓝牙耳机通过 MediaSession 直接触发暂停（与 App 内按钮同源）。 */
    internal fun pauseFromSession() {
        store.setOptimisticPlaying(false)
        if (store.state.value.outputTargetId != "local" && !isSandboxMode()) {
            dispatchRemoteControl("pause")
            pushWidgetState(force = true)
            return
        }
        loadJob?.cancel()
        player?.let {
            it.playWhenReady = false
            it.pause()
        }
        reportPlaylistProgressIfActive(finished = false, force = true)
        pushWidgetState(force = true)
    }

    fun attachExternalPlayer(exoPlayer: ExoPlayer) {
        if (player === exoPlayer) return
        val oldPlayer = player
        oldPlayer?.let {
            it.removeListener(playerListener)
            runCatching {
                it.playWhenReady = false
                it.pause()
                it.stop()
                it.release()
            }
        }
        player = exoPlayer
        exoPlayer.addListener(playerListener)
        applyEffectiveVolume()
        dsp.attachToSession(exoPlayer.audioSessionId)
    }

    private fun ensurePlayer(): ExoPlayer {
        player?.let { return it }
        val audioAttributes = AudioAttributes.Builder()
            .setUsage(C.USAGE_MEDIA)
            .setContentType(C.AUDIO_CONTENT_TYPE_MUSIC)
            .build()
        val builder = ExoPlayer.Builder(context)
            .setAudioAttributes(audioAttributes, true)
            .setHandleAudioBecomingNoisy(true)
            .setWakeMode(C.WAKE_MODE_NETWORK)

        val client = okHttpClient
        if (client != null) {
            val dsFactory = CacheAwareDataSourceFactory(
                context = context,
                okHttpClient = client,
                audioCacheManager = audioCacheManager,
                tokenProvider = tokenProvider,
            )
            builder.setMediaSourceFactory(DefaultMediaSourceFactory(dsFactory))
        }

        val exo = builder.build()
        exo.addListener(playerListener)
        player = exo
        applyEffectiveVolume()
        dsp.attachToSession(exo.audioSessionId)
        return exo
    }

    fun setForeground(foreground: Boolean) {
        isForeground = foreground
    }

    fun togglePlayPause() {
        val s = store.state.value
        val track = s.currentTrack ?: return
        val nextPlaying = !s.isPlaying
        store.setOptimisticPlaying(nextPlaying)

        if (s.outputTargetId != "local" && !isSandboxMode()) {
            dispatchRemoteControl(if (nextPlaying) "play" else "pause")
            pushWidgetState(force = true)
            return
        }

        if (nextPlaying) {
            ensureServiceStarted()
            val curExo = player
            if (activeTrackId != track.id || curExo == null || curExo.mediaItemCount == 0) {
                prepareAndPlay(track, startFromMs = store.currentPositionMs())
            } else {
                applyEffectiveVolume()
                curExo.play()
            }
        } else {
            loadJob?.cancel()
            player?.let {
                it.playWhenReady = false
                it.pause()
            }
            reportPlaylistProgressIfActive(finished = false, force = true)
        }
        pushWidgetState(force = true)
    }

    private fun isSandboxMode(): Boolean = when (repository) {
        is SwitchingRepository -> repository.isSandboxMode()
        is NetworkRepository -> false
        else -> true
    }

    private fun activeNetworkRepository(): NetworkRepository? = when (repository) {
        is NetworkRepository -> repository
        is SwitchingRepository -> if (!repository.isSandboxMode()) repository.network else null
        else -> null
    }

    private fun reportPlaylistProgressIfActive(finished: Boolean, force: Boolean = false) {
        val plId = activePlaylistId ?: return
        val track = store.state.value.currentTrack ?: return
        val netRepo = activeNetworkRepository() ?: return
        val now = System.currentTimeMillis()
        if (!force && now - lastProgressReportWallMs < 10_000L) return
        lastProgressReportWallMs = now
        val posMs = store.currentPositionMs()
        val sessMs = activePlaylistSessionMs.takeIf { it > 0L } ?: now
        scope.launch {
            netRepo.reportPlaylistProgress(
                playlistId = plId,
                track = track,
                positionMs = posMs,
                finished = finished,
                sessionMs = sessMs,
            )
        }
    }

    private fun activeRemoteTarget(): OutputTarget? {
        val id = store.state.value.outputTargetId
        if (id == "local") return null
        return repository.outputTargets.value.firstOrNull { it.id == id }
    }

    private fun dispatchRemoteControl(
        action: String,
        volume: Int? = null,
        mode: String? = null,
        positionMs: Long? = null,
    ) {
        val target = activeRemoteTarget() ?: return
        val netRepo = activeNetworkRepository() ?: return
        scope.launch {
            netRepo.sendRemoteControl(
                target = target,
                action = action,
                volume = volume,
                mode = mode,
                positionMs = positionMs,
            ).onFailure { err ->
                store.setErrorMessage(err.message ?: "控制 ${target.name} 失败")
            }
        }
    }

    fun selectOutputForControl(targetId: String) {
        val prevTargetId = store.state.value.outputTargetId
        store.setOutputTarget(targetId)
        store.setErrorMessage(null)
        store.setBuffering(false)
        if (targetId == "local") {
            // 切回本机观看时，彻底清除远端音箱元数据，并严格以本机真实 ExoPlayer 状态校准（推走暂停后必显示「停着」而非「仍在播放」）
            store.clearRemotePlaybackMeta()
            val localPlaying = player?.let { it.isPlaying || it.playWhenReady } == true
            val localPosMs = if (player != null && activeTrackId != null) {
                currentScaledPositionMs()
            } else {
                store.currentPositionMs()
            }
            store.reconcileClock(
                actualPositionMs = localPosMs,
                isPlaying = localPlaying,
            )
            pushWidgetState(force = true)
            return
        }
        if (prevTargetId == "local") {
            loadJob?.cancel()
            player?.let {
                it.playWhenReady = false
                it.pause()
            }
        }
        store.clearRemotePlaybackMeta()
        // 若目标音箱正在播放，立刻从实时流同步它的曲目与进度；若空闲则立即置为未播放，绝不把上台设备的播放态串过来
        val netRepo = activeNetworkRepository()
        val snap = netRepo?.liveState?.value
        val flow = snap?.onDeck(targetId)
        if (netRepo != null && snap != null && flow != null) {
            scope.launch { applyRemoteLiveFlow(netRepo, snap, flow) }
        } else {
            store.reconcileClock(actualPositionMs = 0L, isPlaying = false)
        }
        pushWidgetState(force = true)
    }

    fun cyclePlayMode(): PlayMode {
        val next = store.cyclePlayMode()
        if (store.state.value.outputTargetId != "local" && !isSandboxMode()) {
            val wire = when (next) {
                PlayMode.Sequential -> "order"
                PlayMode.Loop -> "loop"
                PlayMode.RepeatOne -> "one"
                PlayMode.Shuffle -> "shuffle"
            }
            dispatchRemoteControl("mode", mode = wire)
        }
        return next
    }

    fun playTrack(track: Track, startFromMs: Long = 0L) {
        activePlaylistId = null
        driftJob?.cancel()
        store.setQueue(listOf(track), startIndex = 0, autoPlay = true)
        if (startFromMs > 0L) {
            store.commitScrub(startFromMs)
        }
        val targetId = store.state.value.outputTargetId
        if (targetId != "local" && !isSandboxMode()) {
            handoffToOutput(targetId)
            pushWidgetState(force = true)
            return
        }
        ensureServiceStarted()
        prepareAndPlay(track, startFromMs = startFromMs)
        pushWidgetState(force = true)
        requestServerDriftList(track.id)
    }

    /** 1:1 对齐 web/src/here.ts:379-394：单曲在本机开播后，向服务端拉取算好的续接列表追加到队尾。 */
    private fun requestServerDriftList(anchorTrackId: String) {
        if (isSandboxMode()) return
        val netRepo = activeNetworkRepository() ?: return
        driftJob?.cancel()
        driftJob = scope.launch(Dispatchers.IO) {
            val qualityKey = store.state.value.qualityTier.key
            netRepo.fetchHereRandomList(qualityKey).onSuccess { (listName, songs) ->
                val cur = store.state.value
                if (cur.outputTargetId == "local" && cur.currentTrack?.id == anchorTrackId && cur.queue.size <= 4) {
                    store.appendDriftTracks(songs, listName)
                }
            }
        }
    }

    fun playQueue(tracks: List<Track>, startIndex: Int = 0, startFromMs: Long = 0L, playlistId: String? = null) {
        if (tracks.isEmpty()) return
        activePlaylistId = playlistId?.takeIf { it.isNotBlank() }
        activePlaylistSessionMs = System.currentTimeMillis()
        lastProgressReportWallMs = 0L
        store.setQueue(tracks, startIndex, autoPlay = true)
        if (startFromMs > 0L) {
            store.commitScrub(startFromMs)
        }
        val targetId = store.state.value.outputTargetId
        if (targetId != "local" && !isSandboxMode()) {
            handoffToOutput(targetId)
            pushWidgetState(force = true)
            return
        }
        ensureServiceStarted()
        prepareAndPlay(tracks[startIndex.coerceIn(0, tracks.lastIndex)], startFromMs = startFromMs)
        reportPlaylistProgressIfActive(finished = false, force = true)
        pushWidgetState(force = true)
    }

    fun selectQueueIndex(index: Int) {
        store.selectTrackAt(index, autoPlay = true)
        val track = store.state.value.currentTrack ?: return
        val targetId = store.state.value.outputTargetId
        if (targetId != "local" && !isSandboxMode()) {
            handoffToOutput(targetId)
            pushWidgetState(force = true)
            return
        }
        ensureServiceStarted()
        prepareAndPlay(track, startFromMs = 0L)
        reportPlaylistProgressIfActive(finished = false, force = true)
        pushWidgetState(force = true)
    }

    fun nextTrack() {
        if (store.state.value.outputTargetId != "local" && !isSandboxMode()) {
            dispatchRemoteControl("next")
            val nextIdx = store.computeNextIndex()
            store.selectTrackAt(nextIdx, autoPlay = true)
            return
        }
        val nextIdx = store.computeNextIndex()
        selectQueueIndex(nextIdx)
    }

    fun prevTrack() {
        if (store.state.value.outputTargetId != "local" && !isSandboxMode()) {
            if (store.currentPositionMs() > 4_000L) {
                seekTo(0L)
                return
            }
            dispatchRemoteControl("previous")
            val prevIdx = store.computePrevIndex()
            store.selectTrackAt(prevIdx, autoPlay = true)
            return
        }
        if (store.currentPositionMs() > 4_000L) {
            seekTo(0L)
            return
        }
        val prevIdx = store.computePrevIndex()
        selectQueueIndex(prevIdx)
    }

    fun seekTo(targetMs: Long) {
        store.commitScrub(targetMs)
        if (store.state.value.outputTargetId != "local" && !isSandboxMode()) {
            dispatchRemoteControl("seek", positionMs = targetMs)
            return
        }
        val exo = player ?: return
        val track = store.state.value.currentTrack ?: return
        val exoDur = exo.duration.takeIf { it > 0L && it != C.TIME_UNSET }
        val mappedMs = if (isUsingSandboxSynth) {
            val synthDur = exoDur ?: 12_000L
            (targetMs % synthDur).coerceIn(0L, (synthDur - 50L).coerceAtLeast(0L))
        } else {
            val maxDur = (exoDur ?: track.durationMs).coerceAtLeast(100L)
            targetMs.coerceIn(0L, (maxDur - 50L).coerceAtLeast(0L))
        }
        exo.seekTo(mappedMs)
    }

    fun setVolume(volume: Float) {
        store.setVolume(volume)
        if (store.state.value.outputTargetId != "local" && !isSandboxMode()) {
            dispatchRemoteControl("volume", volume = (volume.coerceIn(0f, 1f) * 100f).toInt())
            return
        }
        applyEffectiveVolume()
    }

    /**
     * 无缝切换输出（1:1 对齐 `web/src/components/SwitchOutput.tsx` + `web/src/handoff.ts`）：
     * - 推往音箱/电视时先发接力请求并等待服务端确认目标已响起来，成功后再暂停本机并切目标；
     * - 失败时本机保持继续播放，不打断听歌，并把明确错误原因返回给界面；
     * - 从小爱音箱切回本机或切往另一台设备时，先读音箱实时快照，接上后再暂停源音箱。
     */
    suspend fun switchOutputTo(
        targetId: String,
        onStage: (String) -> Unit = {},
    ): Result<String> {
        val s = store.state.value
        val prevTargetId = s.outputTargetId
        val targets = repository.outputTargets.value
        val target = targets.firstOrNull { it.id == targetId }
            ?: if (targetId == "local") OutputTarget("local", "本机", "", OutputKind.Local, true) else null
            ?: return Result.failure(IllegalStateException("找不到目标输出设备"))
        val netRepo = activeNetworkRepository()

        // 沙盒模式或未联网：本地切换显示目标
        if (netRepo == null) {
            store.setOutputTarget(targetId)
            store.setErrorMessage(null)
            if (targetId == "local") {
                if (s.isPlaying) {
                    s.currentTrack?.let { prepareAndPlay(it, store.currentPositionMs()) }
                }
            } else {
                loadJob?.cancel()
                player?.let {
                    it.playWhenReady = false
                    it.pause()
                }
            }
            return Result.success(target.name)
        }

        // 场景 1：切回本机
        if (targetId == "local") {
            val qualityKey = s.qualityTier.key
            val prevTarget = targets.firstOrNull { it.id == prevTargetId }
            if (prevTarget != null && prevTarget.kind == OutputKind.XiaoAi) {
                onStage("正在读取进度…")
                val askedMs = System.currentTimeMillis()
                val snapRes = netRepo.takeSpeakerSnapshot(prevTarget.id, qualityKey)
                val snap = snapRes.getOrNull()
                if (snap != null && snap.tracks.isNotEmpty()) {
                    onStage("正在切回本机…")
                    val idx = snap.index.coerceIn(0, snap.tracks.lastIndex)
                    val readMidMs = askedMs + (System.currentTimeMillis() - askedMs) / 2L
                    val compensatedPosMs = (snap.positionMs + (System.currentTimeMillis() - readMidMs).coerceAtLeast(0L))
                        .coerceAtLeast(0L)
                    val playableTrack = netRepo.ensurePlayableTrack(snap.tracks[idx], qualityKey)
                    val patchedQueue = snap.tracks.toMutableList().apply { this[idx] = playableTrack }
                    store.setOutputTarget("local")
                    store.setErrorMessage(null)
                    store.setQueue(patchedQueue, idx, autoPlay = true)
                    store.commitScrub(compensatedPosMs)
                    ensureServiceStarted()
                    prepareAndPlay(playableTrack, startFromMs = compensatedPosMs, autoPlay = true)
                    // 优先按 run_id 精准暂停，失败或无 run_id 时立即兜底发送通用 pause，确保音箱必定停下
                    val pausedByRun = if (snap.runId > 0L) {
                        netRepo.pauseSpeakerHandoff(prevTarget.id, snap.runId).isSuccess
                    } else false
                    if (!pausedByRun) {
                        netRepo.sendRemoteControl(prevTarget, "pause")
                    }
                    pushWidgetState(force = true)
                    return Result.success(target.name)
                }

                // 快照返回 409（如音箱时钟短时过期或刚确认播放）但当前已知在播曲目时，使用当前曲目+估算进度兜底续播并停掉音箱
                val fallbackCur = s.currentTrack?.let { netRepo.ensurePlayableTrack(it, qualityKey) }
                if (fallbackCur != null && !fallbackCur.streamUrl.isNullOrBlank()) {
                    onStage("正在切回本机…")
                    val estPosMs = store.currentPositionMs().coerceAtLeast(0L)
                    store.setOutputTarget("local")
                    store.setErrorMessage(null)
                    val updatedQueue = if (s.queue.isNotEmpty() && s.currentIndex in s.queue.indices) {
                        s.queue.toMutableList().apply { this[s.currentIndex] = fallbackCur }
                    } else {
                        listOf(fallbackCur)
                    }
                    val targetIdx = if (s.queue.isNotEmpty() && s.currentIndex in updatedQueue.indices) s.currentIndex else 0
                    store.setQueue(updatedQueue, targetIdx, autoPlay = true)
                    store.commitScrub(estPosMs)
                    ensureServiceStarted()
                    prepareAndPlay(fallbackCur, startFromMs = estPosMs, autoPlay = true)
                    netRepo.sendRemoteControl(prevTarget, "pause")
                    pushWidgetState(force = true)
                    return Result.success(target.name)
                }

                return Result.failure(
                    snapRes.exceptionOrNull() ?: IllegalStateException("小爱当前没有可接续的歌"),
                )
            }
            onStage("正在切回本机…")
            store.setOutputTarget("local")
            store.setErrorMessage(null)
            s.currentTrack?.let { cur ->
                val playable = netRepo.ensurePlayableTrack(cur, qualityKey)
                val estPos = store.currentPositionMs().coerceAtLeast(0L)
                store.setOptimisticPlaying(true)
                ensureServiceStarted()
                prepareAndPlay(playable, startFromMs = estPos, autoPlay = true)
            }
            pushWidgetState(force = true)
            return Result.success(target.name)
        }

        // 场景 2：推往远程音箱或电视
        val modeWire = when (s.playMode) {
            PlayMode.Sequential -> "order"
            PlayMode.Loop -> "loop"
            PlayMode.RepeatOne -> "one"
            PlayMode.Shuffle -> "shuffle"
        }
        val prevTarget = targets.firstOrNull { it.id == prevTargetId }
        val sourceSnap = if (prevTarget != null && prevTarget.kind == OutputKind.XiaoAi && prevTarget.id != target.id) {
            onStage("正在读取进度…")
            netRepo.takeSpeakerSnapshot(prevTarget.id).getOrNull()
        } else {
            onStage("正在读取进度…")
            null
        }
        if (sourceSnap == null && s.queue.isEmpty()) {
            return Result.failure(IllegalStateException("当前没有正在播放的歌曲"))
        }

        onStage("正在等它接上…")
        store.setBuffering(true)
        val res = if (sourceSnap != null && sourceSnap.items.isNotEmpty()) {
            netRepo.handoffToRemote(
                target = target,
                queue = sourceSnap.tracks.ifEmpty { s.queue },
                index = sourceSnap.index,
                positionMs = sourceSnap.positionMs,
                mode = sourceSnap.mode,
                playlistId = sourceSnap.playlistId,
                listName = sourceSnap.listName,
                drift = sourceSnap.drift,
                sessionMs = sourceSnap.sessionMs,
                explicitItems = sourceSnap.items,
            )
        } else {
            netRepo.handoffToRemote(
                target = target,
                queue = s.queue,
                index = s.currentIndex,
                positionMs = store.currentPositionMs(),
                mode = modeWire,
                playlistId = activePlaylistId,
                sessionMs = activePlaylistSessionMs,
            )
        }

        val pushedPosMs = sourceSnap?.positionMs ?: store.currentPositionMs()
        return res.fold(
            onSuccess = {
                // 先切 outputTargetId 再暂停本地 ExoPlayer，避免 playerListener 把远程播放态覆盖成「停着」
                store.setOutputTarget(targetId)
                store.setBuffering(false)
                store.reconcileClock(actualPositionMs = pushedPosMs, isPlaying = true)
                if (prevTargetId == "local") {
                    loadJob?.cancel()
                    player?.let {
                        it.playWhenReady = false
                        it.pause()
                    }
                } else if (prevTarget != null && prevTarget.kind == OutputKind.XiaoAi && sourceSnap != null && sourceSnap.runId > 0L) {
                    scope.launch { netRepo.pauseSpeakerHandoff(prevTarget.id, sourceSnap.runId) }
                }
                store.setErrorMessage(null)
                pushWidgetState(force = true)
                Result.success(target.name)
            },
            onFailure = { err ->
                store.setBuffering(false)
                Result.failure(err)
            },
        )
    }

    fun handoffToOutput(targetId: String) {
        scope.launch {
            switchOutputTo(targetId).onFailure { err ->
                val targetName = repository.outputTargets.value.firstOrNull { it.id == targetId }?.name ?: "目标设备"
                store.setErrorMessage(err.message ?: "推送到 $targetName 失败")
            }
        }
    }

    private fun effectiveTargetVolume(): Float = store.state.value.volume.coerceIn(0f, 1f)

    private fun applyEffectiveVolume() {
        player?.volume = effectiveTargetVolume()
    }

    private fun prepareAndPlay(track: Track, startFromMs: Long, autoPlay: Boolean = true) {
        loadJob?.cancel()
        if (autoPlay && store.state.value.outputTargetId == "local") {
            // 点播/切歌瞬间立即进入取流等待态（1:1 对齐 Web here.ts:359），直至 ExoPlayer 真正出声再熄灭
            store.setBuffering(true)
        }
        loadJob = scope.launch {
            val sim = repository.simulation.value
            if (sim.slowNetworkMs > 0L) {
                store.setBuffering(true)
                delay(sim.slowNetworkMs)
            }
            val exo = ensurePlayer()
            val qualityKey = store.state.value.qualityTier.key
            activeQualityKey = qualityKey
            val cachedLocal = audioCacheManager?.getCompleteFile(track.id, qualityKey)
            val resolvedStreamUrl = track.streamUrl?.takeIf { it.isNotBlank() }
                ?: activeNetworkRepository()?.resolveStreamUrlForTrack(track, qualityKey)
            val mediaUri: Uri
            val synthMode: Boolean
            when {
                cachedLocal != null -> {
                    mediaUri = Uri.fromFile(cachedLocal)
                    synthMode = false
                }
                !resolvedStreamUrl.isNullOrBlank() -> {
                    mediaUri = Uri.parse(resolveStreamUrlForQuality(resolvedStreamUrl, qualityKey))
                    synthMode = false
                }
                isSandboxMode() -> {
                    val asset = audioGenerator.getOrCreateAudio(track.id, track.chordProfile)
                    mediaUri = Uri.fromFile(asset.file)
                    synthMode = true
                }
                else -> {
                    // 正式模式下无本地缓存且无流地址，绝不静默播放 12s 沙盒合成音
                    isUsingSandboxSynth = false
                    exo.pause()
                    store.setBuffering(false)
                    store.setOptimisticPlaying(false)
                    store.setErrorMessage("《${track.title}》暂无可用播放地址")
                    pushWidgetState(force = true)
                    return@launch
                }
            }
            store.setErrorMessage(null)
            isUsingSandboxSynth = synthMode

            val artworkUri = if (!track.coverUrl.isNullOrBlank()) {
                Uri.parse(track.coverUrl)
            } else {
                Uri.parse("trackferry://artwork/${Uri.encode(track.id)}")
            }
            val mediaItem = MediaItem.Builder()
                .setMediaId(track.id)
                .setCustomCacheKey("${track.id}@@$qualityKey")
                .setUri(mediaUri)
                .setMediaMetadata(
                    MediaMetadata.Builder()
                        .setTitle(track.title)
                        .setDisplayTitle(track.title)
                        .setArtist(track.artist)
                        .setSubtitle(track.artist)
                        .setAlbumTitle(track.album)
                        .setArtworkUri(artworkUri)
                        .build()
                )
                .build()

            val isNewTrack = activeTrackId != track.id
            activeTrackId = track.id
            if (isNewTrack) {
                val targetId = store.state.value.outputTargetId
                val outputName = repository.outputTargets.value
                    .firstOrNull { it.id == targetId }?.name ?: "本机"
                repository.recordPlayHistory(track, outputName)
            }
            exo.setMediaItem(mediaItem)
            // 仅沙盒 12s 合成演示音频使用单曲循环填充整首歌时长；正式真实音频严格不循环，自然播完由 STATE_ENDED 驱动切歌
            exo.repeatMode = if (synthMode) Player.REPEAT_MODE_ONE else Player.REPEAT_MODE_OFF
            exo.prepare()
            if (startFromMs > 0L) {
                exo.seekTo(if (synthMode) startFromMs % 12_000L else startFromMs)
            }
            if (autoPlay && store.state.value.isPlaying && store.state.value.outputTargetId == "local") {
                applyEffectiveVolume()
                exo.play()
                // 网络流等待 ExoPlayer 真实进入 STATE_READY / onIsPlayingChanged(true) 再关闭取流光弧；本地合成音或已就绪缓存直接结束等待
                if (synthMode || (cachedLocal != null && exo.playbackState == Player.STATE_READY)) {
                    store.setBuffering(false)
                }
            } else {
                exo.playWhenReady = false
                exo.pause()
                store.setBuffering(false)
            }
            dsp.attachToSession(exo.audioSessionId)
            pushWidgetState(force = true)
        }
    }

    private fun handleTrackEnded() {
        val mode = store.state.value.playMode
        if (mode == PlayMode.RepeatOne) {
            seekTo(0L)
            player?.play()
        } else {
            val nextIdx = store.computeNextIndex(autoAdvance = true)
            if (nextIdx < 0) {
                reportPlaylistProgressIfActive(finished = true, force = true)
                store.setOptimisticPlaying(false)
                player?.pause()
                pushWidgetState(force = true)
            } else {
                selectQueueIndex(nextIdx)
            }
        }
    }

    private fun ensureServiceStarted() {
        if (serviceStarted && controllerFuture != null) return
        serviceStarted = true
        runCatching {
            // 规范通过 MediaController + SessionToken 绑定 MediaLibraryService：
            // 无论前台点播还是锁屏/小组件/耳机后台恢复，Media3 都会自动拉起服务并展示通知栏与锁屏播控卡片，
            // 彻底规避 Android 8+ 后台 startService 限制与 ForegroundServiceDidNotStartInTimeException。
            val token = SessionToken(context, ComponentName(context, TrackFerryPlaybackService::class.java))
            controllerFuture = MediaController.Builder(context, token).buildAsync()
        }
        if (isForeground) {
            runCatching {
                context.startService(Intent(context, TrackFerryPlaybackService::class.java))
            }
        }
    }

    private var lastTickWallMs = System.currentTimeMillis()
    private var lastWidgetKey = ""

    private fun startClockLoop() {
        clockJob?.cancel()
        clockJob = scope.launch {
            while (isActive) {
                val now = System.currentTimeMillis()
                val dt = (now - lastTickWallMs).coerceIn(16L, 250L)
                lastTickWallMs = now

                val s = store.state.value
                val track = s.currentTrack

                if (s.isPlaying && track != null) {
                    val exo = player
                    val nextPos: Long
                    val actualDur: Long
                    if (!isUsingSandboxSynth && s.outputTargetId == "local" && exo != null) {
                        actualDur = exo.duration.takeIf { it > 0L && it != C.TIME_UNSET } ?: track.durationMs
                        nextPos = exo.currentPosition.coerceAtLeast(0L)
                        store.advanceClock(actualPositionMs = nextPos, actualDurationMs = actualDur)
                    } else {
                        actualDur = track.durationMs
                        nextPos = (store.currentPositionMs() + dt)
                        if (nextPos >= actualDur) {
                            handleTrackEnded()
                        } else {
                            store.advanceClock(actualPositionMs = nextPos, actualDurationMs = actualDur)
                        }
                    }
                    reportPlaylistProgressIfActive(finished = false, force = false)
                    if (now - lastWidgetPushMs >= 1_500L) {
                        lastWidgetPushMs = now
                        pushWidgetState(force = false)
                    }
                }
                delay(500L)
            }
        }
    }

    private fun pushWidgetState(force: Boolean) {
        val s = store.state.value
        val track = s.currentTrack
        val pos = store.currentPositionMs() + s.lyricOffsetMs
        scope.launch(Dispatchers.IO) {
            val lyrics = track?.let { repository.getLyrics(it.id) }.orEmpty()
            val lyricText = lyrics.lastOrNull { it.startMs <= pos }?.text
                ?: lyrics.firstOrNull()?.text
                ?: if (track?.isInstrumental == true) "纯音乐，请静心聆听" else ""
            val key = "${track?.id}|${s.isPlaying}|$lyricText"
            if (!force && key == lastWidgetKey) return@launch
            lastWidgetKey = key

            val widgetState = WidgetPlaybackState(
                title = track?.title ?: "未播放",
                artist = track?.artist ?: "TrackFerry",
                lyric = lyricText,
                isPlaying = s.isPlaying,
                qualityLabel = s.qualityTier.shortLabel.substringBefore(" · "),
            )
            TrackFerryWidgetUpdater.syncAndRefresh(context, widgetState, force = force)
        }
    }

    private fun currentScaledPositionMs(): Long {
        val cur = store.currentPositionMs()
        val exo = player ?: return cur
        return if (isUsingSandboxSynth) cur else exo.currentPosition.coerceAtLeast(0L)
    }

    /** 停掉本机播放并清空队列；正在音箱或电视上放的不受影响。可在任意线程调用。 */
    fun stopAndClear() {
        store.clearQueue()
        scope.launch {
            loadJob?.cancel()
            activeTrackId = null
            activePlaylistId = null
            isUsingSandboxSynth = false
            player?.run {
                stop()
                clearMediaItems()
            }
            pushWidgetState(force = true)
        }
    }

    fun release() {
        loadJob?.cancel()
        clockJob?.cancel()
        controllerFuture?.let { MediaController.releaseFuture(it) }
        controllerFuture = null
        dsp.release()
        player?.removeListener(playerListener)
        player?.release()
        player = null
    }
}
