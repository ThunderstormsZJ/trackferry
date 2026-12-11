package main

import (
	"errors"
	"slices"
	"testing"
)

func TestServerName(t *testing.T) {
	for in, want := range map[string]string{
		"Coco":         "Coco",
		" fnos.local ": "fnos",
		"":             "TrackFerry",
		"localhost":    "TrackFerry",
		"3f2a9c01be47": "TrackFerry",
		"3f2a9c01be473f2a9c01be473f2a9c01be473f2a9c01be473f2a9c01be47aaaa": "TrackFerry",
		"书房的飞牛": "书房的飞牛",
	} {
		if got := serverName(func() (string, error) { return in, nil }); got != want {
			t.Errorf("%q: got %q, want %q", in, got, want)
		}
	}
	if got := serverName(func() (string, error) { return "Coco", errors.New("no") }); got != "TrackFerry" {
		t.Errorf("error: got %q", got)
	}
}

func TestMDNSTXTRecords(t *testing.T) {
	got := mdnsTXTRecords("pin1234567890", "客厅 NAS", "1.2.3", "srv-uuid-001", 18561)
	want := []string{
		"protocol=1",
		"id=pin1234567890",
		"name=客厅 NAS",
		"version=1.2.3",
		"port=18561",
		"client_proto=1",
		"server_id=srv-uuid-001",
	}
	if !slices.Equal(got, want) {
		t.Fatalf("mdnsTXTRecords = %v, want %v", got, want)
	}
	// 默认主端口回退 18561
	gotDefault := mdnsTXTRecords("pin", "TrackFerry", "1.0.0", "srv-2", 0)
	if !slices.Contains(gotDefault, "port=18561") || !slices.Contains(gotDefault, "client_proto=1") || !slices.Contains(gotDefault, "server_id=srv-2") {
		t.Fatalf("default port fallback failed: %v", gotDefault)
	}
}
