package api

import (
	"context"
	"net/http"
	"strconv"
	"strings"
	"time"

	"trackferry/internal/alarm"
	"trackferry/internal/online"
	"trackferry/internal/store"
)

type alarmView struct {
	store.Alarm
	DeviceName string              `json:"device_name"`
	Next       []alarm.PreviewItem `json:"next"`
	CalWarn    string              `json:"calendar_warning,omitempty"`
	Active     *alarm.ActiveState  `json:"active,omitempty"`
}

func (s *Server) alarmsList(w http.ResponseWriter, r *http.Request) {
	if s.Alarms == nil {
		writeJSON(w, http.StatusOK, map[string]any{"alarms": []alarmView{}, "years": []int{}})
		return
	}
	ctx := r.Context()
	list, err := s.Store.Alarms(ctx)
	if err != nil {
		writeError(w, http.StatusInternalServerError, "internal", err.Error())
		return
	}
	devs, _ := s.Store.Devices(ctx)
	devName := make(map[string]string, len(devs))
	for _, d := range devs {
		devName[d.DeviceID] = firstNonEmpty(d.Alias, d.Name)
	}
	active := s.Alarms.Active()
	now := time.Now()
	out := make([]alarmView, 0, len(list))
	for _, a := range list {
		next, warn := s.Alarms.Calendar.PreviewNext(now, a.Hour, a.Minute, a.RepeatKind, a.WeekdaysMask, 3)
		v := alarmView{Alarm: a, DeviceName: devName[a.DeviceID], Next: next, CalWarn: warn}
		if st, ok := active[a.ID]; ok {
			cp := st
			v.Active = &cp
		}
		out = append(out, v)
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"alarms": out,
		"years":  s.Alarms.Calendar.Years(),
	})
}

func parseAlarmPayload(w http.ResponseWriter, r *http.Request) (store.Alarm, bool) {
	var in store.Alarm
	if !readJSON(w, r, &in) {
		return in, false
	}
	in.Name = strings.TrimSpace(in.Name)
	if in.Name == "" {
		in.Name = "音乐闹钟"
	}
	if len([]rune(in.Name)) > 32 {
		writeError(w, http.StatusBadRequest, "bad_name", "闹钟名称不能超过 32 个字")
		return in, false
	}
	if in.DeviceID == "" {
		writeError(w, http.StatusBadRequest, "bad_device", "请选择目标音箱")
		return in, false
	}
	if in.Hour < 0 || in.Hour > 23 || in.Minute < 0 || in.Minute > 59 {
		writeError(w, http.StatusBadRequest, "bad_time", "闹钟时间不合法")
		return in, false
	}
	switch in.RepeatKind {
	case alarm.RepeatOnce, alarm.RepeatWeekdays, alarm.RepeatCNWorkday, alarm.RepeatCNRestday, alarm.RepeatCNHoliday:
	default:
		writeError(w, http.StatusBadRequest, "bad_repeat", "不支持的重复规则")
		return in, false
	}
	if in.RepeatKind == alarm.RepeatWeekdays && (in.WeekdaysMask <= 0 || in.WeekdaysMask > 0b1111111) {
		writeError(w, http.StatusBadRequest, "bad_weekdays", "请至少选择一天")
		return in, false
	}
	switch in.SourceKind {
	case "track", "online", "list", "favorites", "chart":
	default:
		writeError(w, http.StatusBadRequest, "bad_source", "不支持的闹钟音源类型")
		return in, false
	}
	if strings.TrimSpace(in.SourceRef) == "" {
		in.SourceRef = "{}"
	}
	ref := alarm.ParseSourceRef(in.SourceRef)
	switch in.SourceKind {
	case "track":
		if ref.TrackID <= 0 {
			writeError(w, http.StatusBadRequest, "bad_source_ref", "请先搜索并选择一首曲库单曲")
			return in, false
		}
	case "online":
		if strings.TrimSpace(ref.Key) == "" && strings.TrimSpace(ref.Title) == "" {
			writeError(w, http.StatusBadRequest, "bad_source_ref", "请先搜索并选择一首 Subsonic 或在线单曲")
			return in, false
		}
	case "list":
		if strings.TrimSpace(ref.ListID) == "" {
			writeError(w, http.StatusBadRequest, "bad_source_ref", "请先选择一张歌单")
			return in, false
		}
	case "chart":
		if strings.TrimSpace(ref.Platform) == "" || strings.TrimSpace(ref.ChartKey) == "" {
			writeError(w, http.StatusBadRequest, "bad_source_ref", "请先选择平台榜单")
			return in, false
		}
	}
	switch in.EndMode {
	case "once":
		in.EndValue = 1
	case "repeat_count":
		if in.EndValue < 1 || in.EndValue > 20 {
			writeError(w, http.StatusBadRequest, "bad_end", "循环次数需在 1 到 20 之间")
			return in, false
		}
	case "duration":
		if in.EndValue < 1 || in.EndValue > 60 {
			writeError(w, http.StatusBadRequest, "bad_end", "播放时长需在 1 到 60 分钟之间")
			return in, false
		}
	default:
		in.EndMode = "once"
		in.EndValue = 1
	}
	if in.Volume < 0 || in.Volume > 100 {
		writeError(w, http.StatusBadRequest, "bad_volume", "音量需在 0 到 100 之间")
		return in, false
	}
	if in.ConflictMode != "skip" {
		in.ConflictMode = "interrupt"
	}
	return in, true
}

func (s *Server) alarmCreate(w http.ResponseWriter, r *http.Request) {
	if s.Alarms == nil {
		writeError(w, http.StatusServiceUnavailable, "unavailable", "当前版本未启用闹钟功能")
		return
	}
	in, ok := parseAlarmPayload(w, r)
	if !ok {
		return
	}
	if _, err := s.Store.Device(r.Context(), in.DeviceID); err != nil {
		writeError(w, http.StatusNotFound, "no_device", "目标音箱不存在")
		return
	}
	created, err := s.Store.CreateAlarm(r.Context(), in, time.Now())
	if err != nil {
		writeError(w, http.StatusInternalServerError, "internal", err.Error())
		return
	}
	s.Log.Info("闹钟　新建闹钟", "名称", created.Name, "时间", strconv.Itoa(created.Hour)+":"+strconv.Itoa(created.Minute))
	writeJSON(w, http.StatusCreated, created)
}

func (s *Server) alarmUpdate(w http.ResponseWriter, r *http.Request) {
	if s.Alarms == nil {
		writeError(w, http.StatusServiceUnavailable, "unavailable", "当前版本未启用闹钟功能")
		return
	}
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil || id <= 0 {
		writeError(w, http.StatusBadRequest, "bad_id", "闹钟编号不对")
		return
	}
	in, ok := parseAlarmPayload(w, r)
	if !ok {
		return
	}
	in.ID = id
	updated, err := s.Store.UpdateAlarm(r.Context(), in, time.Now())
	if err != nil {
		writeError(w, http.StatusNotFound, "no_alarm", "找不到这个闹钟")
		return
	}
	s.Log.Info("闹钟　更新闹钟", "名称", updated.Name, "启用", updated.Enabled)
	writeJSON(w, http.StatusOK, updated)
}

func (s *Server) alarmDelete(w http.ResponseWriter, r *http.Request) {
	if s.Alarms == nil {
		writeError(w, http.StatusServiceUnavailable, "unavailable", "当前版本未启用闹钟功能")
		return
	}
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil || id <= 0 {
		writeError(w, http.StatusBadRequest, "bad_id", "闹钟编号不对")
		return
	}
	s.Alarms.Stop(r.Context(), id)
	if err := s.Store.DeleteAlarm(r.Context(), id); err != nil {
		writeError(w, http.StatusNotFound, "no_alarm", "找不到这个闹钟")
		return
	}
	s.Log.Info("闹钟　删除闹钟", "编号", id)
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (s *Server) alarmPreview(w http.ResponseWriter, r *http.Request) {
	if s.Alarms == nil {
		writeJSON(w, http.StatusOK, map[string]any{"items": []alarm.PreviewItem{}})
		return
	}
	var req struct {
		Hour         int    `json:"hour"`
		Minute       int    `json:"minute"`
		RepeatKind   string `json:"repeat_kind"`
		WeekdaysMask int    `json:"weekdays_mask"`
	}
	if !readJSON(w, r, &req) {
		return
	}
	items, warn := s.Alarms.Calendar.PreviewNext(time.Now(), req.Hour, req.Minute, req.RepeatKind, req.WeekdaysMask, 3)
	writeJSON(w, http.StatusOK, map[string]any{"items": items, "warning": warn})
}

func (s *Server) alarmTest(w http.ResponseWriter, r *http.Request) {
	if s.Alarms == nil {
		writeError(w, http.StatusServiceUnavailable, "unavailable", "当前版本未启用闹钟功能")
		return
	}
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil || id <= 0 {
		writeError(w, http.StatusBadRequest, "bad_id", "闹钟编号不对")
		return
	}
	if err := s.Alarms.Test(r.Context(), id); err != nil {
		writeError(w, http.StatusNotFound, "no_alarm", err.Error())
		return
	}
	writeJSON(w, http.StatusAccepted, map[string]any{"ok": true})
}

func (s *Server) alarmStop(w http.ResponseWriter, r *http.Request) {
	if s.Alarms == nil {
		writeError(w, http.StatusServiceUnavailable, "unavailable", "当前版本未启用闹钟功能")
		return
	}
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil || id <= 0 {
		writeError(w, http.StatusBadRequest, "bad_id", "闹钟编号不对")
		return
	}
	ok := s.Alarms.Stop(r.Context(), id)
	writeJSON(w, http.StatusOK, map[string]any{"stopped": ok})
}

func (s *Server) alarmSnooze(w http.ResponseWriter, r *http.Request) {
	if s.Alarms == nil {
		writeError(w, http.StatusServiceUnavailable, "unavailable", "当前版本未启用闹钟功能")
		return
	}
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil || id <= 0 {
		writeError(w, http.StatusBadRequest, "bad_id", "闹钟编号不对")
		return
	}
	if err := s.Alarms.Snooze(r.Context(), id, 5*time.Minute); err != nil {
		writeError(w, http.StatusConflict, "not_ringing", err.Error())
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

// alarmPrepare 在用户选定闹钟单曲后执行可用性核验与本地缓存落盘，确保到点响铃稳定可用。
func (s *Server) alarmPrepare(w http.ResponseWriter, r *http.Request) {
	var req struct {
		SourceKind string `json:"source_kind"`
		SourceRef  string `json:"source_ref"`
	}
	if !readJSON(w, r, &req) {
		return
	}
	ref := alarm.ParseSourceRef(req.SourceRef)
	switch req.SourceKind {
	case "track":
		if s.Library == nil || ref.TrackID <= 0 {
			writeError(w, http.StatusBadRequest, "bad_track", "曲库未就绪或未选定曲目")
			return
		}
		if _, ok := s.Library.Track(ref.TrackID); !ok {
			writeError(w, http.StatusNotFound, "no_track", "曲库里找不到这首歌")
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "state": "library", "detail": "曲库曲目已就绪，可直接保存"})

	case "online":
		if s.Router == nil || s.Router.Online == nil {
			writeError(w, http.StatusConflict, "no_online", "当前未启用在线音源或 Subsonic")
			return
		}
		if strings.TrimSpace(ref.Key) == "" && strings.TrimSpace(ref.Title) == "" {
			writeError(w, http.StatusBadRequest, "bad_source_ref", "请先选择一首单曲")
			return
		}
		ctx, cancel := context.WithTimeout(r.Context(), 45*time.Second)
		defer cancel()
		f, err := s.Router.TakeOnline(ctx, ref.Key, ref.Title, ref.Artist)
		if err != nil {
			writeError(w, http.StatusConflict, "prepare_failed", "音源不可用或获取失败："+err.Error())
			return
		}
		key := f.Candidate.Source + ":" + f.Candidate.ID
		if s.Cache != nil {
			if s.Cache.FindKey(key) != nil {
				writeJSON(w, http.StatusOK, map[string]any{"ok": true, "state": "cached", "detail": "已在本地缓存就绪，可直接保存"})
				return
			}
			opener := s.Router.Online.OpenerFor(f, online.Player{Lossless: true})
			if err := s.Cache.Keep(ctx, f, firstNonEmpty(ref.Title, f.Candidate.Title), opener, ""); err == nil {
				writeJSON(w, http.StatusOK, map[string]any{"ok": true, "state": "cached", "detail": "已缓存到本地，响铃稳定可用"})
				return
			}
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "state": "verified", "detail": "已验证音源可播，响铃可用"})

	default:
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "state": "ready", "detail": "已就绪"})
	}
}
