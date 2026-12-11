using System.Text.Json;
using TrackFerry.CoreBridge.Models;

namespace TrackFerry.CoreBridge.Data;

/// <summary>
/// 探活结果。
/// </summary>
public sealed record PingProbeResult(
    bool Reachable,
    string? ServerId,
    string? Version,
    int LatencyMs
);

/// <summary>
/// 探活委托（便于单元测试注入本地模拟探针，严禁测试访问外部真实网络）。
/// </summary>
public delegate Task<PingProbeResult> EndpointPingDelegate(string baseUrl, TimeSpan timeout, CancellationToken ct);

/// <summary>
/// 内外网双地址 400ms 选路管理器（规划 §3.2）。
/// - 启动或切网时优先以 400ms 短超时探测局域网明文 HTTP `/api/client/v1/ping`
/// - 校验返回的 `server_id` 与已绑定服务器一致，防止连错局域网中其他实例（串服）
/// - 局域网可达自动切回原音无损，公网 HTTPS 自动联动至公网音质档位（可手动覆盖）
/// - 切网不打断正在播放的缓冲曲目，从下一首或 Range 续传生效
/// </summary>
public sealed class NetworkRouteManager
{
    public static readonly TimeSpan DefaultLanProbeTimeout = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan DefaultWanProbeTimeout = TimeSpan.FromMilliseconds(1800);

    private readonly EndpointPingDelegate _pingProbe;
    private ServerEndpointConfig? _config;

    public NetworkRouteKind CurrentRoute { get; private set; } = NetworkRouteKind.SandboxOffline;
    public string ActiveBaseUrl { get; private set; } = string.Empty;
    public int LastLatencyMs { get; private set; }
    public string StatusSummary { get; private set; } = "免登录演示模式";
    public bool IsWeakNetworkSimulated { get; set; }

    public event EventHandler<NetworkRouteKind>? RouteChanged;

    public NetworkRouteManager(EndpointPingDelegate? customProbe = null)
    {
        _pingProbe = customProbe ?? DefaultHttpPingAsync;
    }

    public ServerEndpointConfig? CurrentConfig => _config;

    public void Configure(ServerEndpointConfig config)
    {
        _config = config;
    }

    public void EnterSandboxOfflineMode()
    {
        CurrentRoute = NetworkRouteKind.SandboxOffline;
        ActiveBaseUrl = string.Empty;
        LastLatencyMs = 0;
        StatusSummary = "免登录演示模式 (离线同源)";
        RouteChanged?.Invoke(this, CurrentRoute);
    }

    /// <summary>
    /// 执行内外网双地址选路。
    /// </summary>
    public async Task<NetworkRouteKind> EvaluateRouteAsync(bool forceWan = false, CancellationToken ct = default)
    {
        if (_config is null)
        {
            EnterSandboxOfflineMode();
            return CurrentRoute;
        }

        // 1. 若未强制公网且配置了局域网地址，400ms 极速探测局域网直连
        if (!forceWan && !string.IsNullOrWhiteSpace(_config.LanUrl))
        {
            var lanResult = await SafeProbeAsync(_config.LanUrl, DefaultLanProbeTimeout, ct).ConfigureAwait(false);
            if (lanResult.Reachable && IsServerIdValid(lanResult.ServerId))
            {
                SetRoute(NetworkRouteKind.LanDirect, _config.LanUrl, lanResult.LatencyMs,
                    $"局域网直连 · {lanResult.LatencyMs}ms");
                return CurrentRoute;
            }
        }

        // 2. 局域网不可达或串服时，切至公网 HTTPS
        if (!string.IsNullOrWhiteSpace(_config.WanUrl))
        {
            var wanResult = await SafeProbeAsync(_config.WanUrl, DefaultWanProbeTimeout, ct).ConfigureAwait(false);
            if (wanResult.Reachable && IsServerIdValid(wanResult.ServerId))
            {
                SetRoute(NetworkRouteKind.WanHttps, _config.WanUrl, wanResult.LatencyMs,
                    $"公网 HTTPS · {wanResult.LatencyMs}ms");
                return CurrentRoute;
            }
        }

        SetRoute(NetworkRouteKind.Disconnected, string.Empty, 0, "服务器暂不可达");
        return CurrentRoute;
    }

    /// <summary>
    /// 根据当前链路、手动覆盖与弱网模拟状态解析最终生效音质档位。
    /// </summary>
    public AudioQuality ResolveEffectiveQuality(AudioQuality? requestOverride = null)
    {
        if (IsWeakNetworkSimulated)
        {
            return AudioQuality.Low128;
        }

        if (requestOverride.HasValue)
        {
            return requestOverride.Value;
        }

        if (_config?.ManualQualityOverride is { } manual)
        {
            return manual;
        }

        return CurrentRoute switch
        {
            NetworkRouteKind.LanDirect => _config?.LanQuality ?? AudioQuality.Original,
            NetworkRouteKind.WanHttps => _config?.WanQuality ?? AudioQuality.Standard192,
            NetworkRouteKind.SandboxOffline => AudioQuality.Original,
            _ => AudioQuality.Standard192,
        };
    }

    private bool IsServerIdValid(string? reportedServerId)
    {
        if (_config is null || string.IsNullOrWhiteSpace(_config.ServerId))
        {
            return true;
        }
        return string.Equals(_config.ServerId, reportedServerId, StringComparison.Ordinal);
    }

    private void SetRoute(NetworkRouteKind route, string baseUrl, int latencyMs, string summary)
    {
        var changed = CurrentRoute != route || ActiveBaseUrl != baseUrl;
        CurrentRoute = route;
        ActiveBaseUrl = baseUrl;
        LastLatencyMs = latencyMs;
        StatusSummary = summary;
        if (changed)
        {
            RouteChanged?.Invoke(this, route);
        }
    }

    private async Task<PingProbeResult> SafeProbeAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            return await _pingProbe(url, timeout, linked.Token).ConfigureAwait(false);
        }
        catch
        {
            return new PingProbeResult(false, null, null, 0);
        }
    }

    private static async Task<PingProbeResult> DefaultHttpPingAsync(string baseUrl, TimeSpan timeout, CancellationToken ct)
    {
        using var client = new HttpClient { Timeout = timeout };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var pingUrl = $"{baseUrl.TrimEnd('/')}/api/client/v1/ping";
        using var resp = await client.GetAsync(pingUrl, ct).ConfigureAwait(false);
        sw.Stop();

        if (!resp.IsSuccessStatusCode)
        {
            return new PingProbeResult(false, null, null, (int)sw.ElapsedMilliseconds);
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var serverId = root.TryGetProperty("server_id", out var idEl) ? idEl.GetString() : null;
        var version = root.TryGetProperty("version", out var verEl) ? verEl.GetString() : null;
        return new PingProbeResult(true, serverId, version, (int)sw.ElapsedMilliseconds);
    }
}
