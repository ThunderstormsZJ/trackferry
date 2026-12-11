package com.trackferry.nativeapp.core

import org.json.JSONObject

/**
 * Rust `tf-core` 原生 JNI 桥接边界（1:1 对齐 `native-core/crates/tf-core/src/jni_bridge.rs`）。
 *
 * - 真机/模拟器打包了 `libtf_core.so` 时自动走 Rust 原生加速（同源 `internal/names/t2s.txt`、
 *   bundled SQLite + FTS5 曲库镜像与索引查询、拼音/简繁秒搜、强类型协议校验）；
 * - 本地纯 JVM 单元测试环境未加载 `.so` 时平滑回退到 Kotlin 实现，保证零崩溃可测试。
 */
object TfCoreBridge {
    @Volatile
    private var nativeLoaded: Boolean = false

    init {
        nativeLoaded = try {
            System.loadLibrary("tf_core")
            true
        } catch (_: UnsatisfiedLinkError) {
            false
        }
    }

    val isNativeAvailable: Boolean get() = nativeLoaded

    fun coreVersion(): String = if (nativeLoaded) {
        runCatching { nativeCoreVersion() }.getOrDefault("tf-core-kotlin-fallback")
    } else {
        "tf-core-kotlin-fallback"
    }

    fun normalizeCacheKey(ref: String, quality: String): String {
        return if (nativeLoaded) {
            runCatching { nativeNormalizeCacheKey(ref, quality) }.getOrElse { "${ref}_$quality" }
        } else {
            "${ref.replace(Regex("[^A-Za-z0-9_-]"), "_")}_$quality"
        }
    }

    /** 使用与 Go 服务端同源的 `t2s.txt` 将繁体转为简体。 */
    fun toSimplified(text: String): String {
        if (!nativeLoaded || text.isEmpty()) return text
        return runCatching { nativeToSimplified(text) }.getOrDefault(text)
    }

    /** 使用与 Go 服务端同源的简繁+合唱拆词规则判断演唱者是否命中目标歌手。 */
    fun artistMatch(credit: String, want: String): Boolean? {
        if (!nativeLoaded) return null
        return runCatching { nativeArtistMatch(credit, want) }.getOrNull()
    }

    /** 打开或创建 Rust bundled SQLite 曲库镜像（返回原生句柄；未加载 `.so` 时返回 0L）。 */
    fun openLibrary(dbPath: String): Long {
        if (!nativeLoaded) return 0L
        return runCatching { nativeOpenLibrary(dbPath) }.getOrDefault(0L)
    }

    fun closeLibrary(handle: Long) {
        if (!nativeLoaded || handle == 0L) return
        runCatching { nativeCloseLibrary(handle) }
    }

    /** 将服务端 `/api/client/v1/library/sync` 原始响应页原子落入 SQLite，并建 FTS5/拼音/简繁索引。 */
    fun applySyncPageJson(handle: Long, deltaJson: String, isFirstPage: Boolean): JSONObject? {
        if (!nativeLoaded || handle == 0L) return null
        return runCatching { JSONObject(nativeApplySyncPageJson(handle, deltaJson, isFirstPage)) }.getOrNull()
    }

    fun replacePlaylistsJson(handle: Long, playlistsJson: String): Boolean {
        if (!nativeLoaded || handle == 0L) return false
        return runCatching { nativeReplacePlaylistsJson(handle, playlistsJson) }.getOrDefault(false)
    }

    fun getLibraryStatsJson(handle: Long): JSONObject? {
        if (!nativeLoaded || handle == 0L) return null
        return runCatching { JSONObject(nativeGetLibraryStatsJson(handle)) }.getOrNull()
    }

    fun listTracksPageJson(handle: Long, offset: Int, limit: Int): JSONObject? {
        if (!nativeLoaded || handle == 0L) return null
        return runCatching { JSONObject(nativeListTracksPageJson(handle, offset, limit)) }.getOrNull()
    }

    fun tracksByAlbumJson(handle: Long, albumId: String): JSONObject? {
        if (!nativeLoaded || handle == 0L) return null
        return runCatching { JSONObject(nativeTracksByAlbumJson(handle, albumId)) }.getOrNull()
    }

    fun tracksByArtistJson(handle: Long, artistName: String): JSONObject? {
        if (!nativeLoaded || handle == 0L) return null
        return runCatching { JSONObject(nativeTracksByArtistJson(handle, artistName)) }.getOrNull()
    }

    fun searchTracksJson(handle: Long, query: String, limit: Int = 200): JSONObject? {
        if (!nativeLoaded || handle == 0L) return null
        return runCatching { JSONObject(nativeSearchTracksJson(handle, query, limit)) }.getOrNull()
    }

    fun sourceDisplayName(catalogJson: String, source: String, origin: String): String? {
        if (!nativeLoaded) return null
        return runCatching { nativeSourceDisplayName(catalogJson, source, origin) }.getOrNull()
    }

    @JvmStatic
    private external fun nativeCoreVersion(): String

    @JvmStatic
    private external fun nativeNormalizeCacheKey(ref: String, quality: String): String

    @JvmStatic
    private external fun nativeToSimplified(text: String): String

    @JvmStatic
    private external fun nativeArtistMatch(credit: String, want: String): Boolean

    @JvmStatic
    private external fun nativeOpenLibrary(dbPath: String): Long

    @JvmStatic
    private external fun nativeCloseLibrary(handle: Long)

    @JvmStatic
    private external fun nativeApplySyncPageJson(handle: Long, deltaJson: String, isFirstPage: Boolean): String

    @JvmStatic
    private external fun nativeReplacePlaylistsJson(handle: Long, playlistsJson: String): Boolean

    @JvmStatic
    private external fun nativeGetLibraryStatsJson(handle: Long): String

    @JvmStatic
    private external fun nativeListTracksPageJson(handle: Long, offset: Int, limit: Int): String

    @JvmStatic
    private external fun nativeTracksByAlbumJson(handle: Long, albumId: String): String

    @JvmStatic
    private external fun nativeTracksByArtistJson(handle: Long, artistName: String): String

    @JvmStatic
    private external fun nativeSearchTracksJson(handle: Long, query: String, limit: Int): String

    @JvmStatic
    private external fun nativeSourceDisplayName(catalogJson: String, source: String, origin: String): String
}
