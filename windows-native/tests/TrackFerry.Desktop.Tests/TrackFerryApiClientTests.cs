using TrackFerry.CoreBridge.Data;
using TrackFerry.CoreBridge.Models;
using Xunit;

namespace TrackFerry.Desktop.Tests;

public sealed class TrackFerryApiClientTests
{
    [Fact]
    public async Task SpeakerTakeoverAndLiveFlow_ShouldEmitRealtimeRecord()
    {
        using var api = new SandboxTrackFerryApiClient();
        CommandFlowRecord? received = null;
        api.LiveFlowReceived += (_, r) => received = r;

        var speakers = await api.GetSpeakersAsync();
        Assert.NotEmpty(speakers);

        var modeRes = await api.UpdateSpeakerModeAsync(speakers[0].DeviceId, "observe");
        Assert.True(modeRes.Ok);

        var testRes = await api.TestSpeakerTakeoverAsync(speakers[0].DeviceId);
        Assert.True(testRes.Ok);
        Assert.NotNull(received);
        Assert.Equal(speakers[0].DeviceId, received!.DeviceId);
    }

    [Fact]
    public async Task AlarmsAndAiMode_ShouldSupportFullCrudAndDemoQuery()
    {
        using var api = new SandboxTrackFerryApiClient();
        var initialAlarms = await api.GetAlarmsAsync();
        var createRes = await api.CreateAlarmAsync("测试晨间唤醒", "spk-living", 8, 15, "cn_workday", "我的收藏", 42);
        Assert.True(createRes.Ok);

        var updatedAlarms = await api.GetAlarmsAsync();
        Assert.Equal(initialAlarms.Count + 1, updatedAlarms.Count);

        var aiAsk = await api.AskAiDemoAsync("无损音频值得听吗？", "客厅 Sound Pro");
        Assert.True(aiAsk.Ok);
        var history = await api.GetAiHistoryAsync();
        Assert.Contains(history, h => h.Question.Contains("无损音频"));
    }

    [Fact]
    public async Task TvCastMissingAndServerSettings_ShouldPersistChanges()
    {
        using var api = new SandboxTrackFerryApiClient();
        var pairRes = await api.PairTvByCodeAsync("884210", "书房电视");
        Assert.True(pairRes.Ok);
        var tvs = await api.GetTvDevicesAsync();
        Assert.Contains(tvs, t => t.Name == "书房电视");

        var missingBefore = await api.GetMissingTracksAsync();
        Assert.NotEmpty(missingBefore);
        var acqRes = await api.AcquireTrackToLibraryAsync(missingBefore[0].Title, missingBefore[0].Artist);
        Assert.True(acqRes.Ok);

        var saveRes = await api.SaveGeneralSettingsAsync("http://192.168.1.99:18561", 16, true, false);
        Assert.True(saveRes.Ok);
        var snap = await api.GetServerSettingsAsync();
        Assert.Equal("http://192.168.1.99:18561", snap.PublicBaseUrl);
        Assert.Equal(16, snap.CacheLimitGb);
        Assert.False(snap.HomeAssistantEnabled);
    }

    [Fact]
    public async Task HttpApiClient_ShouldMatchRealGoServerRoutesAndMethods()
    {
        var recorded = new List<(string Method, string Path, string Body)>();
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                using (client)
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    var reqLine = await reader.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(reqLine)) continue;
                    var parts = reqLine.Split(' ');
                    var method = parts[0];
                    var path = parts[1];
                    int contentLen = 0;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(line["Content-Length:".Length..].Trim(), out contentLen);
                        }
                    }
                    var bodyChars = new char[contentLen];
                    if (contentLen > 0) await reader.ReadBlockAsync(bodyChars, 0, contentLen);
                    var body = new string(bodyChars);
                    lock (recorded) recorded.Add((method, path, body));

                    var respBody = (method, path) switch
                    {
                        ("GET", "/api/alarms") => "{\"alarms\":[{\"id\":7,\"name\":\"早起\",\"enabled\":false,\"device_id\":\"d1\",\"hour\":7,\"minute\":30,\"repeat_kind\":\"cn_workday\",\"weekdays_mask\":62}]}",
                        ("GET", "/api/session") => "{\"authenticated\":true,\"setup_required\":false,\"build\":{\"version\":\"v1.20.0\",\"commit\":\"abc1234\"}}",
                        ("GET", "/api/library/missing") => "{\"songs\":[{\"title\":\"青石巷\",\"artist\":\"林渡\",\"plays\":3,\"last_ms\":1700000000000,\"owned\":false}]}",
                        ("GET", "/api/ai-mode") => "{\"stream_ready\":true,\"config\":{\"enabled\":true,\"phrase\":\"问渡口\",\"identity\":\"助手\",\"prompt\":\"简洁\",\"wait_cue\":true,\"music_skill\":true,\"chat\":{\"kind\":\"chat\",\"url\":\"https://api.deepseek.com/v1\",\"model\":\"deepseek-chat\",\"has_key\":true},\"speech\":{\"kind\":\"xiaoai\",\"url\":\"\",\"model\":\"\",\"voice\":\"\",\"style\":\"\"},\"fallback\":\"xiaoai\",\"devices\":[{\"id\":\"d1\",\"continuous\":true}]}}",
                        ("POST", "/api/ai-mode/test") => "{\"text\":\"黑胶底噪源于机械摩擦。\",\"ms\":420}",
                        ("POST", "/api/home/token") => "{\"token\":\"real_server_ha_token_999\"}",
                        ("GET", "/api/tv/devices") => "{\"devices\":[{\"id\":\"tv1\",\"name\":\"客厅电视\",\"paired_at\":\"2026-12-10\"}]}",
                        ("GET", "/api/tv/outputs") => "{\"devices\":[{\"id\":\"tv1\",\"online\":true,\"playback\":{\"phase\":\"playing\",\"volume\":66,\"mode\":\"shuffle\",\"current\":{\"title\":\"夜渡潮声\",\"artist\":\"林渡\"}}}]}",
                        ("POST", "/api/tv/devices") => "{\"id\":\"tv2\",\"name\":\"Android TV\"}",
                        ("GET", var p) when p.StartsWith("/api/logs") => "{\"entries\":[{\"seq\":1,\"time\":\"12:00:00\",\"level\":\"info\",\"topic\":\"api\",\"message\":\"ok\"}]}",
                        ("GET", "/api/config/export") => "{\"version\":1,\"settings\":{}}",
                        ("POST", "/api/config/import?dry_run=1") => "{\"dry_run\":true,\"applied_settings\":5,\"applied_devices\":[\"d1\"],\"skipped_devices\":[],\"imported_alarms\":[],\"has_credentials\":false}",
                        ("GET", "/api/public-url") => "{\"url\":\"http://10.0.0.8:18561\",\"config\":\"http://10.0.0.8:18561\",\"ok\":true}",
                        ("GET", "/api/home") => "{\"enabled\":true,\"has_token\":true,\"connected\":2}",
                        ("GET", "/api/storage") => "{\"data\":{\"dir\":\"/data\"},\"limit_mb\":-1,\"used_bytes\":1048576,\"songs\":{\"on\":false,\"bytes\":0,\"songs\":0},\"parts\":[]}",
                        _ => "{\"ok\":true}"
                    };
                    var respBytes = System.Text.Encoding.UTF8.GetBytes(respBody);
                    var header = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {respBytes.Length}\r\nConnection: close\r\n\r\n";
                    var headerBytes = System.Text.Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes);
                    await stream.WriteAsync(respBytes);
                }
            }
        });

        using var api = new HttpTrackFerryApiClient($"http://127.0.0.1:{port}");
        Assert.True((await api.LoginAsync("secret")).Ok);
        Assert.True((await api.UpdateSpeakerOptionsAsync("spk1", "normal", true)).Ok);
        Assert.True((await api.TestSpeakerTakeoverAsync("spk1")).Ok);
        Assert.True((await api.SendSpeakerControlAsync("spk1", "prev")).Ok);

        // A9: session build object + missing songs[] + tv outputs merge + alias rename
        var sess = await api.GetSessionAsync();
        Assert.Equal("v1.20.0 (abc1234)", sess.BuildVersion);
        var missing = await api.GetMissingTracksAsync();
        Assert.Single(missing);
        Assert.Equal("青石巷", missing[0].Title);
        var tvs = await api.GetTvDevicesAsync();
        Assert.Single(tvs);
        Assert.True(tvs[0].Online);
        Assert.Equal("playing", tvs[0].Phase);
        Assert.Equal("夜渡潮声", tvs[0].CurrentTitle);
        Assert.Equal(66, tvs[0].Volume);
        Assert.True((await api.PairTvByCodeAsync("123456", "书房投影")).Ok);

        // A6: AI config unpack + save + test with chat object
        var aiCfg = await api.GetAiConfigAsync();
        Assert.True(aiCfg.Enabled);
        Assert.Equal("问渡口", aiCfg.TriggerPhrase);
        Assert.Equal("chat", aiCfg.Provider);
        Assert.Equal("deepseek-chat", aiCfg.Model);
        Assert.True((await api.SaveAiConfigAsync(aiCfg, "sk-test")).Ok);
        var aiTest = await api.AskAiDemoAsync("你好", "客厅", aiCfg);
        Assert.True(aiTest.Ok);
        Assert.Contains("黑胶底噪", aiTest.Message);

        // A1 / A2 / A3 / A4 / A8
        var haTok = await api.GenerateHomeAssistantTokenAsync();
        Assert.True(haTok.Ok);
        Assert.Equal("real_server_ha_token_999", haTok.Token);
        var logs = await api.GetLogsAsync("info", null, "ok");
        Assert.Single(logs);
        var exp = await api.ExportConfigBackupAsync();
        Assert.True(exp.Ok);
        var imp = await api.ImportConfigBackupAsync(exp.Json, dryRun: true);
        Assert.True(imp.Ok);
        Assert.Equal(5, imp.Report!.AppliedSettings);

        var snap = await api.GetServerSettingsAsync();
        Assert.Equal("http://10.0.0.8:18561", snap.PublicBaseUrl);
        Assert.Equal(-1, snap.CacheLimitMb);
        Assert.Equal(2, snap.HomeAssistantConnected);
        Assert.Empty(snap.LibrarySources); // 绝不回退沙盒假数据

        var snooze = await api.SnoozeAlarmAsync(7);
        Assert.Contains("5 分钟", snooze.Message);
        Assert.True((await api.AcquireTrackToLibraryAsync("夜渡潮声", "林渡舟")).Ok);
        Assert.True((await api.CreateAlarmAsync("晨起", "d1", 7, 0, "cn_workday", "收藏", 35)).Ok);
        Assert.True((await api.ToggleAlarmAsync(7, true)).Ok);
        Assert.True((await api.CheckUpdateAsync()).Ok);

        cts.Cancel();
        listener.Stop();
        await Task.WhenAny(serverTask, Task.Delay(300));

        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/login");
        Assert.Contains(recorded, r => r.Method == "PATCH" && r.Path == "/api/devices/spk1" && r.Body.Contains("\"hush\""));
        Assert.Contains(recorded, r => r.Method == "PATCH" && r.Path == "/api/devices/spk1" && r.Body.Contains("\"mp3\""));
        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/devices/spk1/takeover-test" && r.Body.Contains("\"tone\""));
        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/devices/spk1/control" && r.Body.Contains("\"previous\""));
        Assert.Contains(recorded, r => r.Method == "PUT" && r.Path == "/api/ai-mode" &&
            System.Text.Json.JsonDocument.Parse(r.Body).RootElement.GetProperty("phrase").GetString() == "问渡口" &&
            System.Text.Json.JsonDocument.Parse(r.Body).RootElement.GetProperty("chat").GetProperty("kind").GetString() == "chat" &&
            System.Text.Json.JsonDocument.Parse(r.Body).RootElement.GetProperty("chat").GetProperty("key").GetString() == "sk-test");
        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/ai-mode/test" && r.Body.Contains("\"chat\"") && r.Body.Contains("\"text\""));
        Assert.Contains(recorded, r => r.Method == "PUT" && r.Path == "/api/tv/devices/tv2" &&
            System.Text.Json.JsonDocument.Parse(r.Body).RootElement.GetProperty("name").GetString() == "书房投影");
        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/home/token");
        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/acquire/tasks" && r.Body.Contains("\"songs\""));
        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/alarms" && r.Body.Contains("\"weekdays_mask\":62"));
        Assert.Contains(recorded, r => r.Method == "PUT" && r.Path == "/api/alarms/7" && r.Body.Contains("\"enabled\":true"));
        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/update");
    }

    [Fact]
    public async Task CoreMusicRepository_ShouldAlignClientV1SyncOutputsHandoffCommentsSearchAndFavorites()
    {
        var recorded = new List<(string Method, string Path, string Body)>();
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                using (client)
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    var reqLine = await reader.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(reqLine)) continue;
                    var parts = reqLine.Split(' ');
                    var method = parts[0];
                    var path = parts[1];
                    int contentLen = 0;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(line["Content-Length:".Length..].Trim(), out contentLen);
                        }
                    }
                    var bodyChars = new char[contentLen];
                    if (contentLen > 0) await reader.ReadBlockAsync(bodyChars, 0, contentLen);
                    var body = new string(bodyChars);
                    lock (recorded) recorded.Add((method, path, body));

                    var respBody = (method, path) switch
                    {
                        ("GET", "/api/client/v1/ping") => "{\"server_id\":\"srv-1\",\"name\":\"Mock\",\"version\":\"1.20.0\",\"protocol_version\":1}",
                        ("GET", var p) when p.StartsWith("/api/client/v1/library/sync?since=0") && !p.Contains("cursor=") => "{\"has_more\":true,\"next_cursor\":1,\"tracks\":[{\"id\":1,\"title\":\"第一首\",\"artist\":\"林渡\",\"album\":\"集\",\"duration_ms\":180000,\"favorite\":true}],\"albums\":[{\"id\":\"a1\",\"name\":\"集\",\"artist\":\"林渡\"}],\"artists\":[{\"name\":\"林渡\"}]}",
                        ("GET", var p) when p.StartsWith("/api/client/v1/library/sync?since=0") && p.Contains("cursor=1") => "{\"has_more\":false,\"next_cursor\":0,\"tracks\":[{\"id\":2,\"title\":\"第二首\",\"artist\":\"林渡\",\"album\":\"集\",\"duration_ms\":200000,\"favorite\":false}]}",
                        ("GET", "/api/client/v1/outputs") => "{\"speakers\":[{\"id\":\"spk-1\",\"name\":\"客厅音箱\",\"kind\":\"oh2p\",\"online\":true}],\"tvs\":[{\"id\":\"tv-1\",\"name\":\"客厅电视\",\"kind\":\"tv\",\"online\":true}]}",
                        ("GET", var p) when p.StartsWith("/api/client/v1/comments?") => "{\"on\":true,\"total\":25,\"more\":true,\"items\":[{\"id\":99,\"user\":\"渡客\",\"text\":\"太好听了\",\"likes\":88,\"at\":1700000000000}]}",
                        ("GET", var p) when p.StartsWith("/api/client/v1/search?") => "{\"tracks\":[],\"online\":[{\"key\":\"netease:123\",\"source\":\"netease\",\"title\":\"晴天\",\"artist\":\"周杰伦\",\"duration_ms\":269000}],\"albums\":[{\"id\":\"a1\",\"name\":\"叶惠美\",\"artist\":\"周杰伦\"}],\"artists\":[{\"name\":\"周杰伦\"}]}",
                        ("GET", "/api/client/v1/playlists") => "{\"playlists\":[{\"guid\":\"pl-guid-1\",\"name\":\"深夜\",\"trackCount\":12,\"local\":true}]}",
                        _ => "{\"ok\":true}"
                    };
                    var respBytes = System.Text.Encoding.UTF8.GetBytes(respBody);
                    var header = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {respBytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(header));
                    await stream.WriteAsync(respBytes);
                }
            }
        });

        var testDataDir = Path.Combine(Path.GetTempPath(), "tf-win-api-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDataDir);
        var baseUrl = $"http://127.0.0.1:{port}";
        var router = new NetworkRouteManager();
        using var repo = new CoreMusicRepository(testDataDir, "test-pc", router);
        repo.ConfigureServer(new ServerEndpointConfig("srv-1", "Mock", baseUrl, "", "tok-1"));
        await router.EvaluateRouteAsync(forceWan: false);

        // P9: 两页分页同步合并
        var tracks = await repo.GetLibraryTracksAsync();
        Assert.Equal(2, tracks.Count);
        // P2: outputs 解析 { speakers, tvs }
        var outputs = await repo.GetOutputTargetsAsync();
        Assert.Contains(outputs, o => o.Id == "spk-1" && o.Kind == OutputTargetKind.XiaoAiSpeaker);
        Assert.Contains(outputs, o => o.Id == "tv-1" && o.Kind == OutputTargetKind.AndroidTv);
        // P3: handoff 含 target_type 与 items
        Assert.True(await repo.HandoffToRemoteAsync(OutputTargetKind.AndroidTv, "tv-1", tracks, 0, TimeSpan.FromSeconds(15)));
        // P4: comments 读 items[] 且传 tab=new
        var cmt = await repo.GetCommentsAsync("1", "第一首", "林渡", "new", 0);
        Assert.True(cmt.HasMore);
        Assert.Single(cmt.Items);
        Assert.Equal("太好听了", cmt.Items[0].Content);
        // P5: 已收藏曲目取消收藏发 DELETE
        var favAfter = await repo.ToggleFavoriteAsync("1");
        Assert.False(favAfter);
        // P6: search 完整解析 online/albums/artists
        var srch = await repo.SearchAsync("晴天");
        Assert.Single(srch.OnlineTracks);
        Assert.Single(srch.Albums);
        Assert.Single(srch.Artists);
        // P7: playlists 读 guid 和 trackCount
        var pls = await repo.GetPlaylistsAsync();
        Assert.Single(pls);
        Assert.Equal("pl-guid-1", pls[0].Id);
        Assert.Equal(12, pls[0].DisplayTrackCount);

        cts.Cancel();
        listener.Stop();
        await Task.WhenAny(serverTask, Task.Delay(300));

        Assert.Contains(recorded, r => r.Method == "POST" && r.Path == "/api/client/v1/handoff" && r.Body.Contains("\"target_type\":\"tv\"") && r.Body.Contains("\"items\""));
        Assert.Contains(recorded, r => r.Method == "DELETE" && r.Path == "/api/client/v1/favorites");
        Assert.Contains(recorded, r => r.Method == "GET" && r.Path.Contains("/api/client/v1/comments?") && r.Path.Contains("tab=new"));
    }
}
