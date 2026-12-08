package takeover

import (
	"context"
	"testing"
	"time"

	"trackferry/internal/xiaomi"
)

// A voice pause on LX01 must not let Xiao AI's own queue take the speaker. Pausing is a
// hold: TrackFerry silences anything the speaker starts on its own, and "继续" pushes our
// stream again from where it stopped.
func TestVoicePauseHoldsLX01AndResumes(t *testing.T) {
	e, sp, _ := setup(t)
	e.timing.Look, e.timing.LookClose = 10*time.Millisecond, 10*time.Millisecond
	e.timing.MaxWatch = 5 * time.Second

	r := req(sp)
	r.Hardware = "LX01"
	r.Track.Length = time.Hour
	r.Track.Resume = func(context.Context, time.Duration) (Track, time.Duration, error) {
		return Track{URL: "http://nas/stream/x.wav", Fetched: sp.fetch}, 0, nil
	}

	e.Start(context.Background(), r)
	until(t, "never confirmed", func() bool {
		sp.mu.Lock()
		defer sp.mu.Unlock()
		return sp.playing == xiaomi.OurAudioID
	})

	// "暂停音乐": on LX01 this is a generic silence request, not a control intent.
	e.Hear("d1", Heard{Stop: true})
	until(t, "speaker was not paused", func() bool {
		sp.mu.Lock()
		defer sp.mu.Unlock()
		return sp.playing == ""
	})

	// Xiao AI's own playlist starts anyway, at its own low volume. The hold has to
	// silence it and put the listener's volume back.
	sp.mu.Lock()
	sp.playing = "native-qq"
	sp.volume = 16
	sp.mu.Unlock()
	until(t, "native playlist was not silenced", func() bool {
		sp.mu.Lock()
		defer sp.mu.Unlock()
		return sp.playing == ""
	})
	until(t, "volume was not put back", func() bool {
		sp.mu.Lock()
		defer sp.mu.Unlock()
		return sp.volume == 40
	})

	// "继续" pushes our stream again, not Xiao AI's.
	e.Hear("d1", Heard{Control: "resume"})
	until(t, "did not resume our stream", func() bool {
		sp.mu.Lock()
		defer sp.mu.Unlock()
		return sp.playing == xiaomi.OurAudioID
	})

	e.Hear("d1", Heard{Control: "stop"})
	time.Sleep(50 * time.Millisecond)
}
