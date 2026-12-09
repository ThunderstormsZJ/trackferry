package api

import (
	"bytes"
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"trackferry/internal/alarm"
	"trackferry/internal/config"
	"trackferry/internal/logx"
	"trackferry/internal/store"
)

func newOpsTestServer(t *testing.T) (*Server, http.Handler, *store.Store) {
	t.Helper()
	ctx := context.Background()
	st, err := store.Open(ctx, filepath.Join(t.TempDir(), "t.db"))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = st.Close() })
	_, _ = st.SyncDevices(ctx, []store.DiscoveredDevice{{DeviceID: "d1", Name: "客厅", Hardware: "X08C"}}, time.Now())
	ring := logx.NewRing(100, "")
	var buf bytes.Buffer
	log := logx.NewWithRing(&buf, "", false, ring)
	log.Info("音源　测试", "url", "http://sub.local:4533/rest/stream?id=1&u=bob&t=tok123&s=salt999")
	al := alarm.NewService(st, alarm.NewCalendar(""), log)
	srv := New(Options{
		Config:  config.Config{TakeoverSpeakers: []string{"客厅"}},
		Store:   st,
		Token:   "test-admin-token",
		Build:   Build{Version: "1.0.0-test", Commit: "abc"},
		Boot:    store.Boot{StartedAt: time.Now()},
		Log:     log,
		LogRing: ring,
		Alarms:  al,
	})
	return srv, srv.Handler(), st
}

func doAuthReq(h http.Handler, method, path string, body []byte) *httptest.ResponseRecorder {
	var r *http.Request
	if body != nil {
		r = httptest.NewRequest(method, path, bytes.NewReader(body))
		r.Header.Set("Content-Type", "application/json")
	} else {
		r = httptest.NewRequest(method, path, nil)
	}
	r.Header.Set("Authorization", "Bearer test-admin-token")
	r.Header.Set("X-Requested-With", "trackferry")
	w := httptest.NewRecorder()
	h.ServeHTTP(w, r)
	return w
}

func TestDiagnosticsSanitizesLogsAndSubsonic(t *testing.T) {
	_, h, _ := newOpsTestServer(t)
	w := doAuthReq(h, http.MethodGet, "/api/diagnostics", nil)
	if w.Code != http.StatusOK {
		t.Fatalf("diagnostics status = %d: %s", w.Code, w.Body.String())
	}
	body := w.Body.String()
	for _, leak := range []string{"bob", "tok123", "salt999", "test-admin-token"} {
		if strings.Contains(body, leak) {
			t.Fatalf("诊断报告泄露敏感信息 %q", leak)
		}
	}
}

func TestConfigExportImportAndAlarmSafety(t *testing.T) {
	_, h, st := newOpsTestServer(t)
	ctx := context.Background()
	_ = st.SetSetting(ctx, "demo_pref", "on")
	_ = st.SetDeviceCoverAudioID(ctx, "d1", "123456789")
	_, err := st.CreateAlarm(ctx, store.Alarm{
		Name: "早安", Enabled: true, DeviceID: "d1", Hour: 7, Minute: 30,
		RepeatKind: alarm.RepeatCNWorkday, SourceKind: "favorites", SourceRef: "{}", EndMode: "once", EndValue: 1, ConflictMode: "interrupt",
	}, time.Now())
	if err != nil {
		t.Fatal(err)
	}

	exp := doAuthReq(h, http.MethodGet, "/api/config/export", nil)
	if exp.Code != http.StatusOK {
		t.Fatalf("export status = %d", exp.Code)
	}
	// 注入一条目标环境不存在的 Subsonic 偏好，验证导入能给出 pending_subsonic 提示而不报错
	var backup map[string]any
	if err := json.Unmarshal(exp.Body.Bytes(), &backup); err != nil {
		t.Fatal(err)
	}
	backup["subsonic"] = []map[string]any{
		{"id": "sub-missing", "name": "远端Navidrome", "keep": true, "keep_mp3": false, "cast_mp3": true},
	}
	raw, _ := json.Marshal(backup)

	// 先 dry_run 预检
	dry := doAuthReq(h, http.MethodPost, "/api/config/import?dry_run=1", raw)
	if dry.Code != http.StatusOK {
		t.Fatalf("dry_run status = %d: %s", dry.Code, dry.Body.String())
	}
	var rep struct {
		DryRun          bool     `json:"dry_run"`
		PendingSubsonic []string `json:"pending_subsonic"`
		ImportedAlarms  []string `json:"imported_alarms"`
	}
	if err := json.Unmarshal(dry.Body.Bytes(), &rep); err != nil {
		t.Fatal(err)
	}
	if !rep.DryRun || len(rep.PendingSubsonic) != 1 || rep.PendingSubsonic[0] != "远端Navidrome" {
		t.Fatalf("dry_run 报告异常：%+v", rep)
	}

	// 正式导入，验证按(音箱+名称+时间)去重覆盖且安全默认关闭
	imp := doAuthReq(h, http.MethodPost, "/api/config/import", raw)
	if imp.Code != http.StatusOK {
		t.Fatalf("import status = %d: %s", imp.Code, imp.Body.String())
	}
	alarms, _ := st.Alarms(ctx)
	if len(alarms) != 1 {
		t.Fatalf("重复导入同一闹钟应去重覆盖而非复制，实际 %d 条", len(alarms))
	}
	if alarms[0].Enabled {
		t.Fatalf("导入的闹钟安全起见必须默认关闭")
	}
}
