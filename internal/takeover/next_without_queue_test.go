package takeover

import (
	"context"
	"testing"

	"trackferry/internal/intent"
	"trackferry/internal/store"
)

// "下一首" with no list must keep playing from the library, not hand the speaker to Xiao AI.
func TestNextWithoutAQueuePlaysFromLibrary(t *testing.T) {
	d, sp, _, asked := queueSetup(t)
	ctx := context.Background()
	d.Drop("d1")
	d.Random = func(int) []int64 { return []int64{8, 9} }

	c := store.Command{DeviceID: "d1", RequestKey: "下一首", Query: "下一首", UpstreamMS: 1, SeenMS: 2,
		IntentKind: intent.KindControl, IntentControl: "next", Stage: store.StageObserved}
	if _, err := d.Store.AddCommand(ctx, &c); err != nil {
		t.Fatal(err)
	}
	d.OnCommand(ctx, c, "LX06", store.ModeTakeover)

	if len(sp.started) != 1 || sp.last().Kind != "command" {
		t.Fatalf("did not start a song: %+v", sp.started)
	}
	if q := d.queued("d1"); q == nil || q.list != "接着随机放" {
		t.Fatalf("no random list: %+v", q)
	}
	if len(*asked) == 0 || (*asked)[0] != 9 {
		t.Fatalf("asked for %v, want the second random song", *asked)
	}
}
