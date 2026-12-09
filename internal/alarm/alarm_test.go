package alarm

import (
	"context"
	"path/filepath"
	"testing"
	"time"

	"trackferry/internal/intent"
	"trackferry/internal/store"
	"trackferry/internal/takeover"
)

func TestCalendarWorkdayHolidayAndPreview(t *testing.T) {
	cal := NewCalendar("")
	loc := time.FixedZone("CST", 8*3600)

	// 2026-01-01 元旦放假，不是法定工作日，是法定节假日和休息日
	ny := time.Date(2026, 1, 1, 7, 30, 0, 0, loc)
	if ok, _, known := cal.Matches(ny, RepeatCNWorkday, 0); !known || ok {
		t.Fatalf("2026-01-01 不应命中法定工作日")
	}
	if ok, note, known := cal.Matches(ny, RepeatCNHoliday, 0); !known || !ok || note != "元旦" {
		t.Fatalf("2026-01-01 应命中元旦节假日，实际 ok=%v note=%q", ok, note)
	}

	// 2026-01-04 周日调休补班，应命中法定工作日，不命中休息日
	makeup := time.Date(2026, 1, 4, 7, 30, 0, 0, loc)
	if ok, note, known := cal.Matches(makeup, RepeatCNWorkday, 0); !known || !ok || note == "" {
		t.Fatalf("2026-01-04 调休补班应命中法定工作日，实际 ok=%v note=%q", ok, note)
	}
	if ok, _, _ := cal.Matches(makeup, RepeatCNRestday, 0); ok {
		t.Fatalf("2026-01-04 调休补班不应命中休息日")
	}

	// 预览接下来 3 次工作日响铃（从 2026-01-01 07:00 开始：应跳过 1/1、1/2、1/3，首日为 1/4 调休补班）
	items, warn := cal.PreviewNext(time.Date(2026, 1, 1, 7, 0, 0, 0, loc), 7, 30, RepeatCNWorkday, 0, 3)
	if warn != "" || len(items) != 3 {
		t.Fatalf("预览结果异常 items=%+v warn=%q", items, warn)
	}
	if items[0].Date != "2026-01-04" || items[1].Date != "2026-01-05" || items[2].Date != "2026-01-06" {
		t.Fatalf("预览日期不符合调休规则：%+v", items)
	}
}

func TestAlarmDismissByVoiceAndConflictSkip(t *testing.T) {
	ctx := context.Background()
	st, err := store.Open(ctx, filepath.Join(t.TempDir(), "t.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	_, _ = st.SyncDevices(ctx, []store.DiscoveredDevice{{DeviceID: "d1", Name: "卧室", Hardware: "LX06"}}, time.Now())
	created, err := st.CreateAlarm(ctx, store.Alarm{
		Name:         "早安",
		Enabled:      true,
		DeviceID:     "d1",
		Hour:         7,
		Minute:       30,
		RepeatKind:   RepeatWeekdays,
		WeekdaysMask: 0b1111111,
		SourceKind:   "favorites",
		SourceRef:    "{}",
		EndMode:      "once",
		EndValue:     1,
		ConflictMode: "interrupt",
	}, time.Now())
	if err != nil {
		t.Fatal(err)
	}

	svc := NewService(st, NewCalendar(""), nil)
	started := make(chan struct{}, 1)
	stopped := make(chan struct{}, 1)
	svc.StopDevice = func(context.Context, string) {
		select {
		case stopped <- struct{}{}:
		default:
		}
	}
	svc.Play = func(ctx context.Context, a store.Alarm, d store.Device, _ int, _ time.Duration, onEnd func(takeover.End)) (string, error) {
		started <- struct{}{}
		<-ctx.Done()
		onEnd(takeover.EndOther)
		return "测试曲目", nil
	}

	if err := svc.Test(ctx, created.ID); err != nil {
		t.Fatal(err)
	}
	<-started
	if !svc.IsRinging("d1") {
		t.Fatal("响铃中 IsRinging 应为 true")
	}
	if !intent.IsAlarmDismiss("小爱同学关闭闹钟") {
		t.Fatal("IsAlarmDismiss 应识别关闭闹钟")
	}
	if !svc.DismissByVoice("d1") {
		t.Fatal("语音关闭闹钟应返回 true")
	}
	<-stopped
	if svc.IsRinging("d1") {
		t.Fatal("关闭后 IsRinging 应为 false")
	}
}
