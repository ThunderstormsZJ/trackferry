package alarm

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"sync"
	"time"
)

// 重复规则常量。
const (
	RepeatOnce      = "once"
	RepeatWeekdays  = "weekdays"
	RepeatCNWorkday = "cn_workday" // 中国法定工作日（含周末调休补班）
	RepeatCNRestday = "cn_restday" // 中国法定休息日（含周末与放假）
	RepeatCNHoliday = "cn_holiday" // 仅法定节假日
)

type holidayDay struct {
	Name  string `json:"name"`
	Date  string `json:"date"` // YYYY-MM-DD
	IsOff bool   `json:"isOffDay"`
}

type holidayYearFile struct {
	Year int          `json:"year"`
	Days []holidayDay `json:"days"`
}

// Calendar 提供中国大陆法定节假日与调休日历查询（内置 2026 年离线数据，支持缓存扩展）。
type Calendar struct {
	mu    sync.RWMutex
	dir   string
	years map[int]map[string]holidayDay
}

// NewCalendar 初始化日历；dir 非空时会加载其中已有年份缓存（如 2027.json）。
func NewCalendar(dir string) *Calendar {
	c := &Calendar{
		dir:   dir,
		years: map[int]map[string]holidayDay{},
	}
	c.loadBuiltin()
	if dir != "" {
		c.loadDir(dir)
	}
	return c
}

func (c *Calendar) loadBuiltin() {
	// 2026 年中国大陆法定节假日与调休安排（国务院办公厅通知）。
	raw2026 := []holidayDay{
		// 元旦
		{Name: "元旦", Date: "2026-01-01", IsOff: true},
		{Name: "元旦", Date: "2026-01-02", IsOff: true},
		{Name: "元旦", Date: "2026-01-03", IsOff: true},
		{Name: "元旦调休", Date: "2026-01-04", IsOff: false},
		// 春节
		{Name: "春节调休", Date: "2026-02-14", IsOff: false},
		{Name: "春节", Date: "2026-02-15", IsOff: true},
		{Name: "春节", Date: "2026-02-16", IsOff: true},
		{Name: "春节", Date: "2026-02-17", IsOff: true},
		{Name: "春节", Date: "2026-02-18", IsOff: true},
		{Name: "春节", Date: "2026-02-19", IsOff: true},
		{Name: "春节", Date: "2026-02-20", IsOff: true},
		{Name: "春节", Date: "2026-02-21", IsOff: true},
		{Name: "春节", Date: "2026-02-22", IsOff: true},
		{Name: "春节", Date: "2026-02-23", IsOff: true},
		{Name: "春节调休", Date: "2026-02-28", IsOff: false},
		// 清明节
		{Name: "清明节", Date: "2026-04-04", IsOff: true},
		{Name: "清明节", Date: "2026-04-05", IsOff: true},
		{Name: "清明节", Date: "2026-04-06", IsOff: true},
		// 劳动节
		{Name: "劳动节", Date: "2026-05-01", IsOff: true},
		{Name: "劳动节", Date: "2026-05-02", IsOff: true},
		{Name: "劳动节", Date: "2026-05-03", IsOff: true},
		{Name: "劳动节", Date: "2026-05-04", IsOff: true},
		{Name: "劳动节", Date: "2026-05-05", IsOff: true},
		{Name: "劳动节调休", Date: "2026-05-09", IsOff: false},
		// 端午节
		{Name: "端午节", Date: "2026-06-19", IsOff: true},
		{Name: "端午节", Date: "2026-06-20", IsOff: true},
		{Name: "端午节", Date: "2026-06-21", IsOff: true},
		// 中秋节
		{Name: "中秋节", Date: "2026-09-25", IsOff: true},
		{Name: "中秋节", Date: "2026-09-26", IsOff: true},
		{Name: "中秋节", Date: "2026-09-27", IsOff: true},
		// 国庆节
		{Name: "国庆节调休", Date: "2026-09-20", IsOff: false},
		{Name: "国庆节", Date: "2026-10-01", IsOff: true},
		{Name: "国庆节", Date: "2026-10-02", IsOff: true},
		{Name: "国庆节", Date: "2026-10-03", IsOff: true},
		{Name: "国庆节", Date: "2026-10-04", IsOff: true},
		{Name: "国庆节", Date: "2026-10-05", IsOff: true},
		{Name: "国庆节", Date: "2026-10-06", IsOff: true},
		{Name: "国庆节", Date: "2026-10-07", IsOff: true},
		{Name: "国庆节调休", Date: "2026-10-10", IsOff: false},
	}
	m := make(map[string]holidayDay, len(raw2026))
	for _, d := range raw2026 {
		m[d.Date] = d
	}
	c.years[2026] = m
}

func (c *Calendar) loadDir(dir string) {
	entries, err := os.ReadDir(dir)
	if err != nil {
		return
	}
	for _, e := range entries {
		if e.IsDir() || filepath.Ext(e.Name()) != ".json" {
			continue
		}
		b, err := os.ReadFile(filepath.Join(dir, e.Name()))
		if err != nil {
			continue
		}
		var yf holidayYearFile
		if json.Unmarshal(b, &yf) == nil && yf.Year >= 2020 && len(yf.Days) > 0 {
			m := make(map[string]holidayDay, len(yf.Days))
			for _, d := range yf.Days {
				m[d.Date] = d
			}
			c.years[yf.Year] = m
		}
	}
}

// HasYear 报告是否收录了指定年份的法定节假日数据。
func (c *Calendar) HasYear(year int) bool {
	c.mu.RLock()
	defer c.mu.RUnlock()
	_, ok := c.years[year]
	return ok
}

// Years 返回已收录的年份列表。
func (c *Calendar) Years() []int {
	c.mu.RLock()
	defer c.mu.RUnlock()
	out := make([]int, 0, len(c.years))
	for y := range c.years {
		out = append(out, y)
	}
	return out
}

// Matches 判断某个日期是否命中指定的重复规则，并返回简要说明（如 "调休补班"、"春节"）。
func (c *Calendar) Matches(day time.Time, repeatKind string, weekdaysMask int) (ok bool, note string, known bool) {
	switch repeatKind {
	case RepeatOnce:
		return true, "单次", true
	case RepeatWeekdays:
		if weekdaysMask == 0 {
			return false, "", true
		}
		bit := 1 << uint(day.Weekday())
		return (weekdaysMask & bit) != 0, "", true
	case RepeatCNWorkday, RepeatCNRestday, RepeatCNHoliday:
		c.mu.RLock()
		ym, has := c.years[day.Year()]
		c.mu.RUnlock()
		if !has {
			return false, fmt.Sprintf("尚未收录 %d 年法定日历", day.Year()), false
		}
		key := day.Format("2006-01-02")
		hd, special := ym[key]
		isWeekend := day.Weekday() == time.Saturday || day.Weekday() == time.Sunday
		switch repeatKind {
		case RepeatCNHoliday:
			if special && hd.IsOff {
				return true, hd.Name, true
			}
			return false, "", true
		case RepeatCNRestday:
			if special {
				if hd.IsOff {
					return true, hd.Name, true
				}
				return false, "", true // 调休补班不算休息日
			}
			return isWeekend, "", true
		case RepeatCNWorkday:
			if special {
				if !hd.IsOff {
					return true, hd.Name, true // 周末调休补班
				}
				return false, "", true // 法定放假
			}
			return !isWeekend, "", true
		}
	}
	return false, "", true
}

// PreviewItem 是一次未来的预计响铃日期预览。
type PreviewItem struct {
	Date    string `json:"date"`    // 2026-12-10
	Time    string `json:"time"`    // 07:30
	Weekday string `json:"weekday"` // 周四
	Note    string `json:"note,omitempty"`
}

var cnWeekdays = []string{"周日", "周一", "周二", "周三", "周四", "周五", "周六"}

// PreviewNext 计算从 now 之后的接下来 count 次预计响铃日期（默认最多向后查找 400 天）。
func (c *Calendar) PreviewNext(now time.Time, hour, minute int, repeatKind string, weekdaysMask, count int) ([]PreviewItem, string) {
	if count <= 0 {
		count = 3
	}
	if repeatKind == RepeatOnce {
		count = 1
	}
	out := make([]PreviewItem, 0, count)
	loc := now.Location()
	start := time.Date(now.Year(), now.Month(), now.Day(), hour, minute, 0, 0, loc)
	if !start.After(now) {
		start = start.AddDate(0, 0, 1)
	}
	var warn string
	for i := 0; i < 400 && len(out) < count; i++ {
		d := start.AddDate(0, 0, i)
		ok, note, known := c.Matches(d, repeatKind, weekdaysMask)
		if !known {
			if warn == "" {
				warn = note
			}
			continue
		}
		if ok {
			out = append(out, PreviewItem{
				Date:    d.Format("2006-01-02"),
				Time:    fmt.Sprintf("%02d:%02d", hour, minute),
				Weekday: cnWeekdays[d.Weekday()],
				Note:    note,
			})
		}
	}
	return out, warn
}
