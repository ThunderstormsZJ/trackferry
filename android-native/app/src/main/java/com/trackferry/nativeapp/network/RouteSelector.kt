package com.trackferry.nativeapp.network

import com.trackferry.nativeapp.model.QualityTier
import com.trackferry.nativeapp.model.RouteKind
import com.trackferry.nativeapp.model.RouteStatus
import com.trackferry.nativeapp.model.ServerConfig
import kotlinx.coroutines.withTimeoutOrNull

data class PingResult(
    val reachable: Boolean,
    val serverId: String = "",
    val version: String = "",
    val protocolVersion: String = "1",
    val latencyMs: Int = 0,
)

fun interface PingProbe {
    suspend fun ping(baseUrl: String, timeoutMs: Long): PingResult
}

/**
 * 内外网双地址自动选路器：
 * - 处于 Wi-Fi 时优先 400ms 短超时探测局域网地址；
 * - 校验 `server_id` 防止串服；
 * - 不可达或处于蜂窝网时自动切公网反代，并按链路联动推荐音质档位。
 */
class RouteSelector(
    private val probe: PingProbe,
    private val lanProbeTimeoutMs: Long = 400L,
    private val wanProbeTimeoutMs: Long = 2000L,
) {
    suspend fun selectRoute(
        config: ServerConfig,
        isOnWifi: Boolean,
    ): Pair<RouteStatus, QualityTier> {
        if (config.isSandboxMode) {
            return RouteStatus(
                kind = RouteKind.Sandbox,
                activeUrl = "sandbox://local",
                latencyMs = 8,
                serverId = config.serverId,
            ) to config.lanQuality
        }

        // 没有公网地址时，内网地址就是唯一的路：移动网络下也要试（可能挂着 VPN），并且多等一会儿
        val lanIsOnlyRoute = config.wanUrl.isBlank()
        if ((isOnWifi || lanIsOnlyRoute) && config.lanUrl.isNotBlank()) {
            val timeoutMs = if (lanIsOnlyRoute) wanProbeTimeoutMs else lanProbeTimeoutMs
            val lan = withTimeoutOrNull(timeoutMs + 50L) {
                probe.ping(config.lanUrl.trimEnd('/'), timeoutMs)
            }
            if (lan != null && lan.reachable && matchesServerId(config.serverId, lan.serverId)) {
                return RouteStatus(
                    kind = RouteKind.Lan,
                    activeUrl = config.lanUrl.trimEnd('/'),
                    latencyMs = lan.latencyMs.coerceAtLeast(1),
                    serverId = lan.serverId.ifBlank { config.serverId },
                    bannerMessage = "已切回局域网直连（${lan.latencyMs}ms）· 自动原音无损",
                ) to config.lanQuality
            }
        }

        if (config.wanUrl.isNotBlank()) {
            val wan = withTimeoutOrNull(wanProbeTimeoutMs + 100L) {
                probe.ping(config.wanUrl.trimEnd('/'), wanProbeTimeoutMs)
            }
            if (wan != null && wan.reachable && matchesServerId(config.serverId, wan.serverId)) {
                return RouteStatus(
                    kind = RouteKind.Wan,
                    activeUrl = config.wanUrl.trimEnd('/'),
                    latencyMs = wan.latencyMs.coerceAtLeast(1),
                    serverId = wan.serverId.ifBlank { config.serverId },
                    bannerMessage = "已切至公网反代（${wan.latencyMs}ms）· 已按链路自动选档",
                ) to config.wanQuality
            }
        }

        return RouteStatus(
            kind = RouteKind.Offline,
            activeUrl = "",
            latencyMs = 0,
            serverId = config.serverId,
            bannerMessage = "当前离线，仅可播放本地缓存曲目",
        ) to QualityTier.Standard192
    }

    private fun matchesServerId(expected: String, actual: String): Boolean {
        if (actual.isBlank()) return false
        if (expected.isBlank()) return true
        return expected == actual
    }
}
