package com.trackferry.nativeapp.network

import com.trackferry.nativeapp.model.ServerConfig
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.Interceptor
import okhttp3.Response
import java.io.IOException

/** 公网地址走了明文 HTTP。单独成类，界面据此给出明确提示，而不是笼统的「连不上」。 */
class CleartextNotAllowedException : IOException("公网地址必须使用 HTTPS")

/**
 * 全部 HTTP 客户端共用的一道闸：
 * - 明文 HTTP 只放行局域网。系统的网络安全配置不支持网段，只能全局放开，由这里把关；
 * - 设备令牌等同管理权限，只发给自己的服务端，绝不带给第三方图床或音源；
 * - 曲目里的音频和封面地址是同步时写下的，内外网切换后改走当前可用的地址；
 * - 服务端明确拒绝当前令牌时通知应用回到登录页。
 */
class ServerGate(
    private val config: () -> ServerConfig,
    private val activeBaseUrl: () -> String,
    private val onTokenRejected: (token: String) -> Unit,
) : Interceptor {

    override fun intercept(chain: Interceptor.Chain): Response {
        val cfg = config()
        val original = chain.request()
        val url = followRoute(original.url, cfg)
        if (!isAllowed(url)) throw CleartextNotAllowedException()

        val ownToken = cfg.deviceToken
        val carriesOwnToken = ownToken.isNotBlank() && original.header("Authorization") == "Bearer $ownToken"
        val toOwnServer = serverBases(cfg).any { suffixUnder(url, it) != null }
        val request = original.newBuilder().url(url).apply {
            if (carriesOwnToken && !toOwnServer) removeHeader("Authorization")
        }.build()

        val response = chain.proceed(request)
        if (carriesOwnToken && toOwnServer && isTokenRejection(response.code, response.header("WWW-Authenticate"))) {
            onTokenRejected(ownToken)
        }
        return response
    }

    private fun followRoute(url: HttpUrl, cfg: ServerConfig): HttpUrl {
        if (MEDIA_PATHS.none { url.encodedPath.contains(it) }) return url
        val active = activeBaseUrl().trimEnd('/')
        if (active.isBlank()) return url
        val base = serverBases(cfg).firstOrNull { suffixUnder(url, it) != null } ?: return url
        return "$active${suffixUnder(url, base)}".toHttpUrlOrNull() ?: url
    }

    companion object {
        private val MEDIA_PATHS = listOf("/api/client/v1/stream/", "/api/client/v1/cover/")
        private val LOCAL_SUFFIXES = listOf(".local", ".lan", ".home.arpa", ".localhost")

        private fun serverBases(cfg: ServerConfig): List<HttpUrl> =
            listOf(cfg.lanUrl, cfg.wanUrl).mapNotNull { it.trim().trimEnd('/').toHttpUrlOrNull() }

        /** [url] 属于 [base] 时返回去掉地址前缀后的部分（含查询），否则 null。反代放在子路径下也能认。 */
        private fun suffixUnder(url: HttpUrl, base: HttpUrl): String? {
            if (url.scheme != base.scheme || url.host != base.host || url.port != base.port) return null
            val prefix = base.encodedPath.trimEnd('/')
            if (!url.encodedPath.startsWith("$prefix/")) return null
            return url.encodedPath.removePrefix(prefix) + (url.encodedQuery?.let { "?$it" } ?: "")
        }

        /** 密码填错、小米登录失败也是 401，但只有令牌被拒时服务端才带这个响应头。 */
        fun isTokenRejection(code: Int, authenticate: String?): Boolean =
            code == 401 && authenticate.orEmpty().startsWith("Bearer realm=\"trackferry", ignoreCase = true)

        fun isAllowed(url: HttpUrl): Boolean = url.isHttps || isLocalHost(url.host)

        /** 只看字面，不查 DNS：域名解析结果可以被别人改，不能拿来决定能不能走明文。 */
        fun isLocalHost(rawHost: String): Boolean {
            val host = rawHost.lowercase().removePrefix("[").removeSuffix("]").trimEnd('.')
            if (host.isBlank()) return false
            if (host.contains(':')) return isLocalIpv6(host)
            val octets = host.split('.').map { it.toIntOrNull() }
            if (octets.size == 4 && octets.all { it != null && it in 0..255 }) {
                val a = octets[0]!!
                val b = octets[1]!!
                return a == 10 || a == 127 ||
                    (a == 172 && b in 16..31) ||
                    (a == 192 && b == 168) ||
                    (a == 169 && b == 254) ||
                    (a == 100 && b in 64..127)
            }
            return !host.contains('.') || LOCAL_SUFFIXES.any { host.endsWith(it) }
        }

        private fun isLocalIpv6(host: String): Boolean {
            if (host == "::1") return true
            val first = host.substringBefore(':').toIntOrNull(16) ?: return false
            return first in 0xfc00..0xfdff || first in 0xfe80..0xfebf
        }
    }
}
