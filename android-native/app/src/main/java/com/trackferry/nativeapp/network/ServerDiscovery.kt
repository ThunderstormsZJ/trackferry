package com.trackferry.nativeapp.network

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.os.Build
import android.os.Handler
import android.os.Looper
import com.trackferry.nativeapp.model.DiscoveredServer
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import java.net.Inet4Address
import java.net.InetAddress

/**
 * 局域网 `_trackferry._tcp.` mDNS 自动发现，解析 TXT 记录中的 `server_id`、主端口与实例名。
 */
class ServerDiscovery(context: Context) {
    private val nsdManager: NsdManager? =
        runCatching { context.getSystemService(Context.NSD_SERVICE) as? NsdManager }.getOrNull()

    private val _servers = MutableStateFlow<List<DiscoveredServer>>(emptyList())
    val servers: StateFlow<List<DiscoveredServer>> = _servers.asStateFlow()

    private val rawServiceNames = java.util.concurrent.ConcurrentHashMap<String, String>()
    private var discoveryListener: NsdManager.DiscoveryListener? = null
    private val handler = Handler(Looper.getMainLooper())

    @Suppress("DEPRECATION")
    private fun addressesOf(info: NsdServiceInfo): List<InetAddress> =
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) info.hostAddresses else listOfNotNull(info.host)

    fun startDiscovery() {
        val manager = nsdManager ?: return
        if (discoveryListener != null) return

        val listener = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(serviceType: String) = Unit
            override fun onDiscoveryStopped(serviceType: String) = Unit
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {
                stopDiscovery()
            }

            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {
                discoveryListener = null
            }

            override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                if (!serviceInfo.serviceType.contains("_trackferry")) return
                resolve(manager, serviceInfo, retriesLeft = 5)
            }

            /** 旧系统同一时间只能解析一个服务，家里有两台时第二台会报「正忙」，过一会儿再试。 */
            private fun resolve(manager: NsdManager, serviceInfo: NsdServiceInfo, retriesLeft: Int) {
                @Suppress("DEPRECATION")
                runCatching {
                    manager.resolveService(
                        serviceInfo,
                        object : NsdManager.ResolveListener {
                            override fun onResolveFailed(si: NsdServiceInfo, errorCode: Int) {
                                if (errorCode != NsdManager.FAILURE_ALREADY_ACTIVE || retriesLeft <= 0) return
                                handler.postDelayed({ resolve(manager, serviceInfo, retriesLeft - 1) }, 400L)
                            }

                            override fun onServiceResolved(resolved: NsdServiceInfo) {
                                val host = pickHost(addressesOf(resolved)) ?: return
                                val item = parseTxtRecords(
                                    attrs = resolved.attributes,
                                    resolvedHost = host,
                                    resolvedPort = resolved.port,
                                    serviceName = resolved.serviceName,
                                )
                                rawServiceNames["${item.host}:${item.port}"] = resolved.serviceName
                                _servers.update { list ->
                                    list.filterNot {
                                        (it.host == item.host && it.port == item.port) ||
                                            (item.serverId.isNotBlank() && it.serverId == item.serverId)
                                    } + item
                                }
                            }
                        }
                    )
                }
            }

            override fun onServiceLost(serviceInfo: NsdServiceInfo) {
                val lostName = serviceInfo.serviceName
                _servers.update { list ->
                    list.filterNot { srv ->
                        val ep = "${srv.host}:${srv.port}"
                        val raw = rawServiceNames[ep]
                        val matched = srv.name == lostName || raw == lostName
                        if (matched) rawServiceNames.remove(ep)
                        matched
                    }
                }
            }
        }
        discoveryListener = listener
        runCatching {
            manager.discoverServices("_trackferry._tcp.", NsdManager.PROTOCOL_DNS_SD, listener)
        }
    }

    fun stopDiscovery() {
        val manager = nsdManager ?: return
        val listener = discoveryListener ?: return
        discoveryListener = null
        runCatching { manager.stopServiceDiscovery(listener) }
    }

    companion object {
        /** 优先 IPv4；带网卡后缀的 fe80 地址拼不进网址，不用。 */
        fun pickHost(addresses: List<InetAddress>): String? =
            addresses.firstOrNull { it is Inet4Address }?.hostAddress
                ?: addresses.firstOrNull { !it.isLinkLocalAddress }?.hostAddress?.substringBefore('%')

        /**
         * 解析后端 `_trackferry._tcp` 广播的 mDNS TXT 记录：
         * - 后端 `mdnsTXTRecords` 写的是 `port`（主 HTTP 端口 18561）与 `client_proto=1`；
         * - 同时兼容旧字段 `main_port` / `proto`；
         * - 若 TXT 未提供主端口，避免误连 TV TLS 端口（18562），回落至 18561。
         */
        fun parseTxtRecords(
            attrs: Map<String, ByteArray?>,
            resolvedHost: String,
            resolvedPort: Int,
            serviceName: String,
        ): DiscoveredServer {
            val serverId = attrs["server_id"]?.decodeToString()?.trim().orEmpty()
            val mainPort = attrs["port"]?.decodeToString()?.trim()?.toIntOrNull()?.takeIf { it in 1..65535 }
                ?: attrs["main_port"]?.decodeToString()?.trim()?.toIntOrNull()?.takeIf { it in 1..65535 }
                ?: resolvedPort.takeIf { it in 1..65535 && it != 18562 }
                ?: 18561
            val instanceName = attrs["name"]?.decodeToString()?.trim()
                ?.takeIf { it.isNotBlank() }
                ?: serviceName
            val proto = attrs["client_proto"]?.decodeToString()?.trim()?.takeIf { it.isNotBlank() }
                ?: attrs["proto"]?.decodeToString()?.trim()?.takeIf { it.isNotBlank() }
                ?: attrs["protocol"]?.decodeToString()?.trim()?.takeIf { it.isNotBlank() }
                ?: "1"
            return DiscoveredServer(
                name = instanceName,
                host = resolvedHost,
                port = mainPort,
                serverId = serverId,
                protocolVersion = proto,
            )
        }
    }
}
