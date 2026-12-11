package com.trackferry.nativeapp.core

import com.trackferry.nativeapp.model.EqBand
import com.trackferry.nativeapp.model.EqPreset

/**
 * 10 段 ISO 参量 EQ 标准频点（31Hz - 16kHz）与专业预设：
 * - 前 8 套严格对齐 `web/src/eq.ts`（原声、流行、摇滚、人声、古典、电子、低音、立体声）；
 * - 扩展 4 套发烧场景预设（爵士、深夜、现场、高解析），并支持自动防削波前级衰减计算。
 */
object EqPresets {
    val frequenciesHz = listOf(31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000)
    val frequencyLabels = listOf("31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k")

    /** 10 段频点的上截止频率（供 Android API 28+ `DynamicsProcessing.EqBand` 精确分配频宽） */
    val cutoffFrequenciesHz = floatArrayOf(
        45f, 90f, 180f, 360f, 720f, 1450f, 2900f, 5800f, 11500f, 20000f,
    )

    val presets: List<EqPreset> = listOf(
        EqPreset("flat", "原声", listOf(0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f)),
        EqPreset("pop", "流行", listOf(-1f, 0f, 1.5f, 2.5f, 3.0f, 3.5f, 2.5f, 1.5f, 0.5f, -0.5f)),
        EqPreset("rock", "摇滚", listOf(4.5f, 4.0f, 2.5f, 1.5f, -1.5f, -2.0f, 1.0f, 2.5f, 3.5f, 4.0f)),
        EqPreset("vocal", "人声", listOf(-2.5f, -2.0f, -1.0f, 0.5f, 2.5f, 3.5f, 3.5f, 2.5f, 1.0f, 0.5f)),
        EqPreset("classical", "古典", listOf(3.0f, 2.5f, 1.5f, 0.5f, 0f, 0f, 0.5f, 1.5f, 2.5f, 3.5f)),
        EqPreset("electronic", "电子", listOf(5.0f, 4.5f, 2.5f, 1.0f, 0f, 0.5f, 1.5f, 2.5f, 3.5f, 4.5f)),
        EqPreset("bass", "低音", listOf(6.5f, 6.0f, 4.5f, 2.5f, 0.5f, 0f, 0f, 0f, 0.5f, 0.5f)),
        EqPreset("stereo", "立体声", listOf(1.0f, 0.8f, 0.3f, 0f, 0f, 0f, 0.4f, 0.8f, 1.2f, 1.6f)),
        EqPreset("jazz", "爵士", listOf(2.0f, 1.5f, 1.0f, 2.0f, -1.0f, -1.0f, 0.5f, 1.5f, 2.5f, 2.0f)),
        EqPreset("live", "现场", listOf(-1.5f, 0f, 1.5f, 2.5f, 3.0f, 2.5f, 2.0f, 1.5f, 1.0f, 0.5f)),
        EqPreset("late_night", "深夜", listOf(-3.0f, -2.0f, 0f, 1.5f, 2.0f, 1.5f, 0.5f, -1.0f, -2.5f, -3.5f)),
        EqPreset("hires", "高解析", listOf(1.5f, 1.0f, 0f, -0.5f, 0f, 0.5f, 1.5f, 2.5f, 3.5f, 4.5f)),
    )

    fun presetStereoWidth(presetId: String): Float = when (presetId) {
        "stereo" -> 0.72f
        "live" -> 0.42f
        "classical" -> 0.25f
        else -> 0f
    }

    fun presetBassBoost(presetId: String): Float = when (presetId) {
        "bass" -> 0.55f
        "electronic" -> 0.30f
        else -> 0f
    }

    /**
     * 对齐 `web/src/eq.ts:32` 的防削波前级自动衰减量（dB，<= 0）：
     * 任何频段提升或声场扩展都会按峰值自动压低前级，防止数字削波爆音。
     */
    fun autoPreampDb(bands: List<EqBand>, stereoWidth: Float = 0f, bassBoost: Float = 0f): Float {
        val maxBoost = bands.maxOfOrNull { it.gainDb }?.coerceAtLeast(0f) ?: 0f
        val extraStereo = if (stereoWidth > 0.05f) 1.5f * stereoWidth else 0f
        val extraBass = if (bassBoost > 0.05f) 2.0f * bassBoost else 0f
        return -(maxBoost + extraStereo + extraBass).coerceIn(0f, 12f)
    }

    fun toBands(gainsDb: List<Float>): List<EqBand> {
        return frequenciesHz.indices.map { i ->
            EqBand(
                frequencyHz = frequenciesHz[i],
                label = frequencyLabels[i],
                gainDb = gainsDb.getOrElse(i) { 0f }.coerceIn(-12f, 12f),
            )
        }
    }
}
