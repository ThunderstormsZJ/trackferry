package api

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"net/http"
	"net/url"
	"strings"
)

// SettingPublicURL is where speakers are told to fetch audio. It is kept as a setting rather
// than only in the config file so it can be corrected from the page the listener is already
// looking at — which is also the only place that knows the address they actually reached us by.
const SettingPublicURL = "public_url"

// publicURL is the address speakers must be able to reach: the setting first, then whatever the
// deployment put in the config file.
func (s *Server) publicURL(ctx context.Context) string {
	if v, err := s.Store.Setting(ctx, SettingPublicURL); err == nil {
		if v = strings.TrimSpace(v); v != "" {
			return strings.TrimRight(v, "/")
		}
	}
	return strings.TrimRight(s.Config.PublicBaseURL, "/")
}

// normalisePublicURL accepts what a person would type in an address bar and returns the form the
// speakers need, or an error explaining what is wrong.
func normalisePublicURL(raw string) (string, error) {
	v := strings.TrimSpace(raw)
	if v == "" {
		return "", errors.New("填一个音箱能打开的地址，例如 http://192.168.1.10:18561")
	}
	if !strings.Contains(v, "://") {
		v = "http://" + v
	}
	u, err := url.Parse(v)
	if err != nil {
		return "", errors.New("这个地址读不出来：" + raw)
	}
	if u.Scheme != "http" && u.Scheme != "https" {
		return "", errors.New("只支持 http:// 或 https:// 开头的地址")
	}
	if u.Host == "" || u.Hostname() == "" {
		return "", errors.New("地址里缺少主机名：" + raw)
	}
	if h := u.Hostname(); h == "127.0.0.1" || h == "localhost" || h == "::1" {
		return "", errors.New("不能是 127.0.0.1 或 localhost——音箱会去连它自己，要填这台 NAS 在局域网里的地址")
	}
	u.Path = strings.TrimRight(u.Path, "/")
	u.RawQuery, u.Fragment = "", ""
	return u.String(), nil
}

// The page asks what address the speakers are using, and offers the one the browser reached us
// by as the default: the browser is the only party that knows it for certain.
func (s *Server) publicURLState(w http.ResponseWriter, r *http.Request) {
	cur := s.publicURL(r.Context())
	writeJSON(w, http.StatusOK, map[string]any{
		"url": cur,
		"ok":  cur != "",
	})
}

func (s *Server) publicURLSave(w http.ResponseWriter, r *http.Request) {
	var req struct {
		URL   string `json:"url"`
		Empty bool   `json:"empty"` // 清空，回到配置文件里的值
	}
	if !readJSON(w, r, &req) {
		return
	}
	if req.Empty {
		if err := s.Store.SetSetting(r.Context(), SettingPublicURL, ""); err != nil {
			writeError(w, http.StatusInternalServerError, "internal", err.Error())
			return
		}
		s.clearPublicURL()
		writeJSON(w, http.StatusOK, map[string]any{"url": s.publicURL(r.Context()), "ok": s.publicURL(r.Context()) != ""})
		return
	}
	clean, err := normalisePublicURL(req.URL)
	if err != nil {
		writeError(w, http.StatusBadRequest, "bad_url", err.Error())
		return
	}
	if err := s.Store.SetSetting(r.Context(), SettingPublicURL, clean); err != nil {
		writeError(w, http.StatusInternalServerError, "internal", err.Error())
		return
	}
	// 换地址后新的取歌链接立刻生效，不用重启。
	s.applyPublicURL(clean)
	writeJSON(w, http.StatusOK, map[string]any{"url": clean, "ok": true})
}

// applyPublicURL hands the address to whoever builds speaker URLs.
func (s *Server) applyPublicURL(v string) {
	if s.Stream != nil {
		s.Stream.SetBase(v)
	}
}

func (s *Server) clearPublicURL() {
	if s.Stream != nil {
		s.Stream.SetBase(strings.TrimRight(s.Config.PublicBaseURL, "/"))
	}
}

// 供其它包构造 JSON 时复用，避免各写一遍。
var _ = json.Marshal
var _ = bytes.MinRead
