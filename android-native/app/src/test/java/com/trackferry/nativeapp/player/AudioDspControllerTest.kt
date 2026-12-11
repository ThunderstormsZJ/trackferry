package com.trackferry.nativeapp.player

import com.trackferry.nativeapp.core.EqPresets
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AudioDspControllerTest {

    @Test
    fun `auto preamp compensates peak boost stereo width and bass boost`() {
        val bassPreset = EqPresets.presets.first { it.id == "bass" }
        val bands = EqPresets.toBands(bassPreset.gainsDb)
        val auto = EqPresets.autoPreampDb(bands, stereoWidth = 0f, bassBoost = 0.55f)
        assertTrue("auto preamp must be negative to prevent clipping: $auto", auto <= -6.5f)

        val flat = EqPresets.toBands(EqPresets.presets.first { it.id == "flat" }.gainsDb)
        assertEquals(0f, EqPresets.autoPreampDb(flat), 0.001f)
    }

    @Test
    fun `preset selection bypass toggle and reset update eq state cleanly`() {
        val dsp = AudioDspController()
        dsp.selectPreset("stereo")
        assertEquals("stereo", dsp.eqState.value.presetId)
        assertTrue(dsp.eqState.value.stereoWidth > 0.5f)

        dsp.updateBandGain(2, 5.2f)
        assertEquals("custom", dsp.eqState.value.presetId)
        assertEquals(5.0f, dsp.eqState.value.bands[2].gainDb, 0.01f)

        dsp.toggleBypass()
        assertTrue(dsp.eqState.value.bypassed)
        dsp.toggleBypass()
        assertFalse(dsp.eqState.value.bypassed)

        dsp.setBalance(0.02f)
        assertEquals("tiny balance should snap to center", 0f, dsp.eqState.value.balance, 0.001f)
        dsp.setBalance(-0.4f)
        assertEquals(-0.4f, dsp.eqState.value.balance, 0.001f)

        dsp.resetFlat()
        assertEquals("flat", dsp.eqState.value.presetId)
        assertEquals(0f, dsp.eqState.value.balance, 0.001f)
        assertEquals(0f, dsp.eqState.value.bassBoost, 0.001f)
        assertEquals(0f, dsp.eqState.value.stereoWidth, 0.001f)
        assertTrue(dsp.eqState.value.bands.all { it.gainDb == 0f })
    }
}
