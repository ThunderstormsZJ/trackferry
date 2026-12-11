//! 32-bit float 发烧级 DSP 处理管线：
//! 1. 5 段参量均衡器（60 / 230 / 910 / 3600 / 14k Hz + 8 套与 Web `web/src/eq.ts` 严格一致预设 + Mid-Side 立体声展宽 + 自动前级防削波）
//! 2. ReplayGain（Track / Album 增益 + 防削波软限幅器 Soft Limiter）
//! 3. 平滑淡入淡出 / 切歌交叉淡化（Equal-Power Crossfade）/ 无缝切歌（Gapless 环形衔接）
//! 4. 32 段出声对齐 FFT 频谱分析器（Hann 窗 + 基 2 FFT + 对数频带映射 + 峰值保持/重力回落 + 无锁原子快照）

use std::collections::VecDeque;
use std::f32::consts::PI;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::Arc;

use serde::{Deserialize, Serialize};

/// 均衡器频段数（与 Web `web/src/eq.ts` 及 C# `EqPresets.cs` 严格一致）。
pub const EQ_BAND_COUNT: usize = 5;

/// 5 段参量均衡器中心频率（Hz），与 Web / 桌面端严格一致。
pub const EQ_BAND_FREQS: [f32; EQ_BAND_COUNT] = [60.0, 230.0, 910.0, 3600.0, 14000.0];

/// 8 套与 Web `web/src/eq.ts` 完全一致的 EQ 预设。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EqPreset {
    /// 原声（全平直）。
    Flat,
    /// 低音增强。
    #[serde(alias = "bass_boost")]
    Bass,
    /// 人声清晰。
    #[serde(alias = "vocal_clear")]
    Vocal,
    /// 流行。
    Pop,
    /// 摇滚。
    Rock,
    /// 古典。
    Classical,
    /// 电子。
    Electronic,
    /// 宽广（立体声声场展宽）。
    Stereo,
}

impl EqPreset {
    /// 返回全部 8 套预设枚举。
    pub fn all() -> [EqPreset; 8] {
        [
            EqPreset::Flat,
            EqPreset::Bass,
            EqPreset::Vocal,
            EqPreset::Pop,
            EqPreset::Rock,
            EqPreset::Classical,
            EqPreset::Electronic,
            EqPreset::Stereo,
        ]
    }

    /// 预设中文展示名。
    pub fn display_name(self) -> &'static str {
        match self {
            Self::Flat => "原声",
            Self::Bass => "低音",
            Self::Vocal => "人声",
            Self::Pop => "流行",
            Self::Rock => "摇滚",
            Self::Classical => "古典",
            Self::Electronic => "电子",
            Self::Stereo => "宽广",
        }
    }

    /// 5 段增益值（单位：dB，范围 `-12.0 ..= +12.0`），与 `web/src/eq.ts` 精确一致。
    pub fn gains_db(self) -> [f32; EQ_BAND_COUNT] {
        match self {
            Self::Flat => [0.0, 0.0, 0.0, 0.0, 0.0],
            Self::Bass => [6.0, 4.0, -1.0, 0.0, 1.0],
            Self::Vocal => [-2.0, -1.0, 4.0, 3.0, 1.0],
            Self::Pop => [-1.0, 2.0, 4.0, 2.0, -1.0],
            Self::Rock => [4.0, 2.0, -2.0, 3.0, 4.0],
            Self::Classical => [3.0, 1.0, -1.0, 2.0, 4.0],
            Self::Electronic => [5.0, 2.0, -2.0, 2.0, 5.0],
            Self::Stereo => [1.0, 0.0, 1.0, 2.0, 3.0],
        }
    }

    /// 对应立体声声场宽度倍率（宽广预设为 1.6，其余为 1.0）。
    pub fn stereo_width(self) -> f32 {
        match self {
            Self::Stereo => 1.6,
            _ => 1.0,
        }
    }
}

/// 根据 5 段增益自动计算防削波前级衰减（dB，与 Web `web/src/eq.ts` 一致）。
pub fn compute_preamp_db(gains_db: &[f32]) -> f32 {
    let peak = gains_db.iter().copied().fold(0.0f32, f32::max);
    if peak <= 0.0 {
        0.0
    } else {
        -peak * 0.75
    }
}

/// 单声道双二阶滤波器（Direct Form II Transposed）。
#[derive(Debug, Clone, Copy)]
struct BiquadFilter {
    b0: f32,
    b1: f32,
    b2: f32,
    a1: f32,
    a2: f32,
    z1: [f32; 2],
    z2: [f32; 2],
}

impl BiquadFilter {
    fn bypass() -> Self {
        Self {
            b0: 1.0,
            b1: 0.0,
            b2: 0.0,
            a1: 0.0,
            a2: 0.0,
            z1: [0.0; 2],
            z2: [0.0; 2],
        }
    }

    /// 按 RBJ Audio EQ Cookbook 公式计算 Peaking 滤波器系数。
    fn peaking(sample_rate: f32, freq_hz: f32, q: f32, gain_db: f32) -> Self {
        if gain_db.abs() < 0.01 || freq_hz >= sample_rate * 0.49 {
            return Self::bypass();
        }
        let a = 10.0f32.powf(gain_db / 40.0);
        let w0 = 2.0 * PI * freq_hz / sample_rate;
        let cos_w0 = w0.cos();
        let alpha = w0.sin() / (2.0 * q);

        let b0 = 1.0 + alpha * a;
        let b1 = -2.0 * cos_w0;
        let b2 = 1.0 - alpha * a;
        let a0 = 1.0 + alpha / a;
        let a1 = -2.0 * cos_w0;
        let a2 = 1.0 - alpha / a;

        Self {
            b0: b0 / a0,
            b1: b1 / a0,
            b2: b2 / a0,
            a1: a1 / a0,
            a2: a2 / a0,
            z1: [0.0; 2],
            z2: [0.0; 2],
        }
    }

    /// 低架滤波器（31Hz 频段）。
    fn low_shelf(sample_rate: f32, freq_hz: f32, gain_db: f32) -> Self {
        if gain_db.abs() < 0.01 {
            return Self::bypass();
        }
        let a = 10.0f32.powf(gain_db / 40.0);
        let w0 = 2.0 * PI * freq_hz / sample_rate;
        let cos_w0 = w0.cos();
        let sin_w0 = w0.sin();
        let alpha = sin_w0 / 2.0 * ((a + 1.0 / a) * (1.0 / 0.9 - 1.0) + 2.0).max(0.01).sqrt();
        let two_sqrt_a_alpha = 2.0 * a.sqrt() * alpha;

        let b0 = a * ((a + 1.0) - (a - 1.0) * cos_w0 + two_sqrt_a_alpha);
        let b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cos_w0);
        let b2 = a * ((a + 1.0) - (a - 1.0) * cos_w0 - two_sqrt_a_alpha);
        let a0 = (a + 1.0) + (a - 1.0) * cos_w0 + two_sqrt_a_alpha;
        let a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cos_w0);
        let a2 = (a + 1.0) + (a - 1.0) * cos_w0 - two_sqrt_a_alpha;

        Self {
            b0: b0 / a0,
            b1: b1 / a0,
            b2: b2 / a0,
            a1: a1 / a0,
            a2: a2 / a0,
            z1: [0.0; 2],
            z2: [0.0; 2],
        }
    }

    /// 高架滤波器（16kHz 频段）。
    fn high_shelf(sample_rate: f32, freq_hz: f32, gain_db: f32) -> Self {
        if gain_db.abs() < 0.01 || freq_hz >= sample_rate * 0.49 {
            return Self::bypass();
        }
        let a = 10.0f32.powf(gain_db / 40.0);
        let w0 = 2.0 * PI * freq_hz / sample_rate;
        let cos_w0 = w0.cos();
        let sin_w0 = w0.sin();
        let alpha = sin_w0 / 2.0 * ((a + 1.0 / a) * (1.0 / 0.9 - 1.0) + 2.0).max(0.01).sqrt();
        let two_sqrt_a_alpha = 2.0 * a.sqrt() * alpha;

        let b0 = a * ((a + 1.0) + (a - 1.0) * cos_w0 + two_sqrt_a_alpha);
        let b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cos_w0);
        let b2 = a * ((a + 1.0) + (a - 1.0) * cos_w0 - two_sqrt_a_alpha);
        let a0 = (a + 1.0) - (a - 1.0) * cos_w0 + two_sqrt_a_alpha;
        let a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cos_w0);
        let a2 = (a + 1.0) - (a - 1.0) * cos_w0 - two_sqrt_a_alpha;

        Self {
            b0: b0 / a0,
            b1: b1 / a0,
            b2: b2 / a0,
            a1: a1 / a0,
            a2: a2 / a0,
            z1: [0.0; 2],
            z2: [0.0; 2],
        }
    }

    #[inline]
    fn process_sample(&mut self, channel: usize, x: f32) -> f32 {
        let y = self.b0 * x + self.z1[channel];
        self.z1[channel] = self.b1 * x - self.a1 * y + self.z2[channel];
        self.z2[channel] = self.b2 * x - self.a2 * y;
        y
    }
}

/// 5 段参量均衡器 + Mid-Side 立体声展宽 + 自动前级防削波。
#[derive(Debug, Clone)]
pub struct ParametricEq5 {
    sample_rate: f32,
    enabled: bool,
    gains_db: [f32; EQ_BAND_COUNT],
    stereo_width: f32,
    preamp_linear: f32,
    bands: [BiquadFilter; EQ_BAND_COUNT],
}

/// 兼容旧引用的类型别名。
pub type ParametricEq10 = ParametricEq5;

impl ParametricEq5 {
    pub fn new(sample_rate: u32) -> Self {
        let mut eq = Self {
            sample_rate: sample_rate.max(8_000) as f32,
            enabled: true,
            gains_db: [0.0; EQ_BAND_COUNT],
            stereo_width: 1.0,
            preamp_linear: 1.0,
            bands: [BiquadFilter::bypass(); EQ_BAND_COUNT],
        };
        eq.rebuild_coefficients();
        eq
    }

    pub fn set_sample_rate(&mut self, sample_rate: u32) {
        self.sample_rate = sample_rate.max(8_000) as f32;
        self.rebuild_coefficients();
    }

    pub fn set_enabled(&mut self, enabled: bool) {
        self.enabled = enabled;
    }

    pub fn set_preset(&mut self, preset: EqPreset) {
        self.gains_db = preset.gains_db();
        self.stereo_width = preset.stereo_width();
        self.rebuild_coefficients();
    }

    pub fn set_gains_db(&mut self, gains_db: [f32; EQ_BAND_COUNT]) {
        for (dst, src) in self.gains_db.iter_mut().zip(gains_db.iter()) {
            *dst = src.clamp(-12.0, 12.0);
        }
        self.rebuild_coefficients();
    }

    pub fn set_stereo_width(&mut self, width: f32) {
        self.stereo_width = width.clamp(0.5, 2.0);
    }

    pub fn stereo_width(&self) -> f32 {
        self.stereo_width
    }

    pub fn gains_db(&self) -> [f32; EQ_BAND_COUNT] {
        self.gains_db
    }

    fn rebuild_coefficients(&mut self) {
        let preamp_db = compute_preamp_db(&self.gains_db);
        self.preamp_linear = 10.0f32.powf(preamp_db / 20.0);
        for (i, &freq) in EQ_BAND_FREQS.iter().enumerate() {
            let gain = self.gains_db[i];
            self.bands[i] = if i == 0 {
                BiquadFilter::low_shelf(self.sample_rate, freq, gain)
            } else if i == EQ_BAND_COUNT - 1 {
                BiquadFilter::high_shelf(self.sample_rate, freq, gain)
            } else {
                BiquadFilter::peaking(self.sample_rate, freq, 1.0, gain)
            };
        }
    }

    /// 原地处理立体声交错 32-bit float PCM 帧（前级防削波 -> 5 段滤波 -> Mid-Side 立体声展宽）。
    pub fn process_stereo_interleaved(&mut self, samples: &mut [f32]) {
        if !self.enabled {
            return;
        }
        let preamp = self.preamp_linear;
        let width = self.stereo_width;
        let apply_width = (width - 1.0).abs() > 0.005;
        for frame in samples.chunks_exact_mut(2) {
            let mut l = frame[0] * preamp;
            let mut r = frame[1] * preamp;
            for band in &mut self.bands {
                l = band.process_sample(0, l);
                r = band.process_sample(1, r);
            }
            if apply_width {
                let mid = 0.5 * (l + r);
                let side = 0.5 * (l - r) * width;
                l = mid + side;
                r = mid - side;
            }
            frame[0] = l;
            frame[1] = r;
        }
    }
}

/// ReplayGain 模式。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ReplayGainMode {
    Off,
    Track,
    Album,
}

/// ReplayGain 增益与软限幅器（防削波）。
#[derive(Debug, Clone)]
pub struct ReplayGainLimiter {
    pub mode: ReplayGainMode,
    pub preamp_db: f32,
    linear_gain: f32,
}

impl Default for ReplayGainLimiter {
    fn default() -> Self {
        Self {
            mode: ReplayGainMode::Track,
            preamp_db: 0.0,
            linear_gain: 1.0,
        }
    }
}

impl ReplayGainLimiter {
    /// 根据曲目/专辑 ReplayGain 与峰值元数据计算防削波线性增益。
    pub fn configure_for_track(
        &mut self,
        track_gain_db: Option<f32>,
        album_gain_db: Option<f32>,
        peak: Option<f32>,
    ) {
        let gain_db = match self.mode {
            ReplayGainMode::Off => return self.linear_gain = 1.0,
            ReplayGainMode::Track => track_gain_db.or(album_gain_db).unwrap_or(0.0),
            ReplayGainMode::Album => album_gain_db.or(track_gain_db).unwrap_or(0.0),
        };
        let mut linear = 10.0f32.powf((gain_db + self.preamp_db) / 20.0);
        // 若已知峰值且增益后可能超 0 dBFS，自动压低避免硬削波
        if let Some(p) = peak {
            if p > 0.0 && linear * p > 0.98 {
                linear = 0.98 / p;
            }
        }
        self.linear_gain = linear.clamp(0.05, 4.0);
    }

    pub fn linear_gain(&self) -> f32 {
        self.linear_gain
    }

    /// 应用线性增益、软件音量，并通过 `tanh` 软限幅器防止削波爆音。
    pub fn process_with_volume(&self, samples: &mut [f32], volume: f32) {
        let scale = self.linear_gain * volume.clamp(0.0, 1.5);
        for s in samples.iter_mut() {
            let v = *s * scale;
            // 低于 0.92 保持纯线性位透明，高于 0.92 平滑软限幅
            *s = if v.abs() <= 0.92 {
                v
            } else {
                v.signum() * (0.92 + 0.08 * ((v.abs() - 0.92) / 0.08).tanh())
            };
        }
    }
}

/// 平滑淡入淡出与交叉淡化处理器（切歌防爆音 + Gapless 衔接）。
#[derive(Debug, Clone)]
pub struct FadeProcessor {
    current_gain: f32,
    target_gain: f32,
    step_per_frame: f32,
}

impl Default for FadeProcessor {
    fn default() -> Self {
        Self {
            current_gain: 1.0,
            target_gain: 1.0,
            step_per_frame: 0.0,
        }
    }
}

impl FadeProcessor {
    /// 启动一次淡入/淡出过渡（例如暂停 35ms 淡出、恢复 25ms 淡入）。
    pub fn start_ramp(&mut self, from: f32, to: f32, duration_ms: u32, sample_rate: u32) {
        self.current_gain = from.clamp(0.0, 1.0);
        self.target_gain = to.clamp(0.0, 1.0);
        let total_frames = ((sample_rate as u64 * duration_ms as u64) / 1000).max(1) as f32;
        self.step_per_frame = (self.target_gain - self.current_gain) / total_frames;
    }

    /// 应用平滑包络到立体声交错采样。
    pub fn process_stereo(&mut self, samples: &mut [f32]) {
        if (self.current_gain - self.target_gain).abs() < 1e-6 {
            if (self.current_gain - 1.0).abs() > 1e-6 {
                for s in samples.iter_mut() {
                    *s *= self.current_gain;
                }
            }
            return;
        }
        for frame in samples.chunks_exact_mut(2) {
            frame[0] *= self.current_gain;
            frame[1] *= self.current_gain;
            self.current_gain += self.step_per_frame;
            if (self.step_per_frame > 0.0 && self.current_gain >= self.target_gain)
                || (self.step_per_frame < 0.0 && self.current_gain <= self.target_gain)
            {
                self.current_gain = self.target_gain;
                self.step_per_frame = 0.0;
            }
        }
    }

    /// 切歌等功率交叉淡化（Equal-Power Crossfade）：将 `outgoing` 与 `incoming` 混合写入 `out`。
    pub fn crossfade_equal_power(outgoing: &[f32], incoming: &[f32], out: &mut Vec<f32>) {
        let len = outgoing.len().min(incoming.len());
        let frames = len / 2;
        out.clear();
        out.reserve(len);
        for f in 0..frames {
            let t = if frames > 1 {
                f as f32 / (frames - 1) as f32
            } else {
                1.0
            };
            let g_out = (t * PI * 0.5).cos();
            let g_in = (t * PI * 0.5).sin();
            out.push(outgoing[f * 2] * g_out + incoming[f * 2] * g_in);
            out.push(outgoing[f * 2 + 1] * g_out + incoming[f * 2 + 1] * g_in);
        }
    }
}

/// 无锁 32 段频谱原子快照（UI 按 60/120fps 拉取，绝不跨 FFI 推高频流）。
pub struct SpectrumSnapshot {
    bands: [AtomicU32; 32],
    peaks: [AtomicU32; 32],
}

impl Default for SpectrumSnapshot {
    fn default() -> Self {
        Self::new()
    }
}

impl SpectrumSnapshot {
    pub fn new() -> Self {
        Self {
            bands: std::array::from_fn(|_| AtomicU32::new(0)),
            peaks: std::array::from_fn(|_| AtomicU32::new(0)),
        }
    }

    pub fn store(&self, bars: &[f32; 32], peaks: &[f32; 32]) {
        for i in 0..32 {
            self.bands[i].store(bars[i].to_bits(), Ordering::Relaxed);
            self.peaks[i].store(peaks[i].to_bits(), Ordering::Relaxed);
        }
    }

    pub fn load(&self) -> ([f32; 32], [f32; 32]) {
        let mut bars = [0.0f32; 32];
        let mut peaks = [0.0f32; 32];
        for i in 0..32 {
            bars[i] = f32::from_bits(self.bands[i].load(Ordering::Relaxed));
            peaks[i] = f32::from_bits(self.peaks[i].load(Ordering::Relaxed));
        }
        (bars, peaks)
    }
}

/// 32 段出声对齐 FFT 频谱分析器（Hann 窗 + 1024 点基 2 FFT + 对数频带 + 峰值保持/重力回落 + 延迟对齐）。
pub struct SpectrumAnalyzer32 {
    fft_size: usize,
    sample_rate: f32,
    hann: Vec<f32>,
    ring: VecDeque<f32>,
    /// 按输出硬件延迟对齐的帧缓冲队列（存储 `(due_playout_ms, bars)`）。
    delayed_frames: VecDeque<(u64, [f32; 32])>,
    smoothed: [f32; 32],
    peaks: [f32; 32],
    snapshot: Arc<SpectrumSnapshot>,
}

impl SpectrumAnalyzer32 {
    pub fn new(sample_rate: u32, snapshot: Arc<SpectrumSnapshot>) -> Self {
        let fft_size = 1024usize;
        let hann: Vec<f32> = (0..fft_size)
            .map(|n| 0.5 * (1.0 - (2.0 * PI * n as f32 / (fft_size - 1) as f32).cos()))
            .collect();
        Self {
            fft_size,
            sample_rate: sample_rate.max(8_000) as f32,
            hann,
            ring: VecDeque::with_capacity(fft_size * 2),
            delayed_frames: VecDeque::new(),
            smoothed: [0.0; 32],
            peaks: [0.0; 32],
            snapshot,
        }
    }

    pub fn set_sample_rate(&mut self, sample_rate: u32) {
        self.sample_rate = sample_rate.max(8_000) as f32;
    }

    /// 喂入即将送往声卡的立体声 PCM，并按 `now_ms + output_latency_ms` 入队对齐出声时刻。
    pub fn push_stereo_pcm(&mut self, interleaved: &[f32], now_ms: u64, output_latency_ms: u64) {
        for frame in interleaved.chunks_exact(2) {
            let mono = 0.5 * (frame[0] + frame[1]);
            self.ring.push_back(mono);
        }

        while self.ring.len() >= self.fft_size {
            let raw_bars = self.compute_32_bands();
            // 50% 重叠滑动窗口提升时域平滑度
            for _ in 0..(self.fft_size / 2) {
                self.ring.pop_front();
            }
            self.delayed_frames
                .push_back((now_ms.saturating_add(output_latency_ms), raw_bars));
        }

        self.flush_due_frames(now_ms);
    }

    /// 按当前播放时钟弹出已到达出声时刻的频谱帧并更新峰值保持与原子快照。
    pub fn flush_due_frames(&mut self, current_playout_ms: u64) {
        let mut latest: Option<[f32; 32]> = None;
        while let Some(&(due_ms, bars)) = self.delayed_frames.front() {
            if due_ms <= current_playout_ms {
                latest = Some(bars);
                self.delayed_frames.pop_front();
            } else {
                break;
            }
        }

        // 若无延迟（或处于直接测试模式），确保队列中至少最新帧在 due==now 时刷新
        if let Some(raw) = latest {
            for i in 0..32 {
                // 上升快、回落平滑
                self.smoothed[i] = if raw[i] > self.smoothed[i] {
                    self.smoothed[i] * 0.35 + raw[i] * 0.65
                } else {
                    self.smoothed[i] * 0.80 + raw[i] * 0.20
                };
                // 峰值保持与重力回落
                if self.smoothed[i] >= self.peaks[i] {
                    self.peaks[i] = self.smoothed[i];
                } else {
                    self.peaks[i] = (self.peaks[i] - 0.015).max(self.smoothed[i]);
                }
            }
            self.snapshot.store(&self.smoothed, &self.peaks);
        }
    }

    fn compute_32_bands(&self) -> [f32; 32] {
        let n = self.fft_size;
        let mut re = vec![0.0f32; n];
        let mut im = vec![0.0f32; n];
        for i in 0..n {
            re[i] = self.ring[i] * self.hann[i];
        }
        fft_radix2(&mut re, &mut im);

        let nyquist = self.sample_rate * 0.5;
        let min_freq = 24.0f32;
        let max_freq = nyquist.min(18_000.0);
        let log_ratio = (max_freq / min_freq).ln();
        let bin_hz = self.sample_rate / n as f32;

        let mut bands = [0.0f32; 32];
        for b in 0..32 {
            let f_lo = min_freq * (log_ratio * (b as f32 / 32.0)).exp();
            let f_hi = min_freq * (log_ratio * ((b + 1) as f32 / 32.0)).exp();
            let k_lo = ((f_lo / bin_hz).floor() as usize).clamp(1, n / 2 - 1);
            let k_hi = ((f_hi / bin_hz).ceil() as usize).clamp(k_lo + 1, n / 2);

            let mut max_mag = 0.0f32;
            for k in k_lo..k_hi {
                let mag = (re[k] * re[k] + im[k] * im[k]).sqrt() / (n as f32 * 0.5);
                if mag > max_mag {
                    max_mag = mag;
                }
            }
            // 转换到 dBFS 并映射到 [0.0, 1.0]（-64 dB .. 0 dB）
            let db = 20.0 * (max_mag.max(1e-6)).log10();
            bands[b] = ((db + 64.0) / 64.0).clamp(0.0, 1.0);
        }
        bands
    }
}

/// 纯 Rust 原地基 2 Cooley-Tukey FFT（`re.len()` 必须为 2 的幂）。
fn fft_radix2(re: &mut [f32], im: &mut [f32]) {
    let n = re.len();
    debug_assert!(n.is_power_of_two());

    // 位反转重排
    let mut j = 0usize;
    for i in 1..n {
        let mut bit = n >> 1;
        while j & bit != 0 {
            j ^= bit;
            bit >>= 1;
        }
        j ^= bit;
        if i < j {
            re.swap(i, j);
            im.swap(i, j);
        }
    }

    let mut len = 2usize;
    while len <= n {
        let half = len >> 1;
        let angle = -2.0 * PI / len as f32;
        let wlen_re = angle.cos();
        let wlen_im = angle.sin();
        for start in (0..n).step_by(len) {
            let mut w_re = 1.0f32;
            let mut w_im = 0.0f32;
            for k in 0..half {
                let u_re = re[start + k];
                let u_im = im[start + k];
                let v_re = re[start + k + half] * w_re - im[start + k + half] * w_im;
                let v_im = re[start + k + half] * w_im + im[start + k + half] * w_re;
                re[start + k] = u_re + v_re;
                im[start + k] = u_im + v_im;
                re[start + k + half] = u_re - v_re;
                im[start + k + half] = u_im - v_im;

                let next_w_re = w_re * wlen_re - w_im * wlen_im;
                w_im = w_re * wlen_im + w_im * wlen_re;
                w_re = next_w_re;
            }
        }
        len <<= 1;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn eq_bass_boost_increases_low_frequency_energy() {
        let sr = 48_000u32;
        let mut eq_low = ParametricEq5::new(sr);
        eq_low.set_preset(EqPreset::Bass);
        let mut eq_mid = ParametricEq5::new(sr);
        eq_mid.set_preset(EqPreset::Bass);

        let mut low_samples = Vec::with_capacity(4800 * 2);
        let mut mid_samples = Vec::with_capacity(4800 * 2);
        for n in 0..4800 {
            let sl = 0.2 * (2.0 * PI * 40.0 * n as f32 / sr as f32).sin();
            low_samples.push(sl);
            low_samples.push(sl);
            let sm = 0.2 * (2.0 * PI * 1000.0 * n as f32 / sr as f32).sin();
            mid_samples.push(sm);
            mid_samples.push(sm);
        }
        eq_low.process_stereo_interleaved(&mut low_samples);
        eq_mid.process_stereo_interleaved(&mut mid_samples);
        let rms_low: f32 =
            (low_samples.iter().map(|x| x * x).sum::<f32>() / low_samples.len() as f32).sqrt();
        let rms_mid: f32 =
            (mid_samples.iter().map(|x| x * x).sum::<f32>() / mid_samples.len() as f32).sqrt();
        assert!(
            rms_low > rms_mid * 1.5,
            "低音预设相对 1kHz 中频应显著提升低频能量 (low={rms_low}, mid={rms_mid})"
        );
    }

    #[test]
    fn eq_stereo_width_expands_side_energy() {
        let sr = 48_000u32;
        let mut eq = ParametricEq5::new(sr);
        eq.set_gains_db([0.0; 5]);
        eq.set_stereo_width(1.6);
        let mut samples = vec![0.6f32, 0.2, -0.4, 0.2];
        eq.process_stereo_interleaved(&mut samples);
        // 原差值 0.4，展宽 1.6x 后差值应约为 0.64
        let diff = (samples[0] - samples[1]).abs();
        assert!(
            (diff - 0.64).abs() < 0.02,
            "Mid-Side 展宽应放大左右声道差值，实际 diff={}",
            diff
        );
    }

    #[test]
    fn replay_gain_soft_limiter_prevents_clipping() {
        let mut rg = ReplayGainLimiter::default();
        rg.configure_for_track(Some(6.0), None, Some(0.95));
        let mut samples = vec![1.5, -1.5, 0.5, -0.5];
        rg.process_with_volume(&mut samples, 1.2);
        assert!(samples.iter().all(|s| s.abs() <= 1.0));
    }

    #[test]
    fn spectrum_analyzer_detects_1khz_peak_with_latency_alignment() {
        let sr = 48_000u32;
        let snap = Arc::new(SpectrumSnapshot::new());
        let mut analyzer = SpectrumAnalyzer32::new(sr, snap.clone());

        let mut pcm = Vec::with_capacity(2048 * 2);
        for n in 0..2048 {
            let s = 0.7 * (2.0 * PI * 1000.0 * n as f32 / sr as f32).sin();
            pcm.push(s);
            pcm.push(s);
        }

        // 模拟 40ms 声卡硬件延迟：在 t=100ms 喂入，此时出声时刻为 140ms，尚未出声
        analyzer.push_stereo_pcm(&pcm, 100, 40);
        let (bars_early, _) = snap.load();
        assert!(bars_early.iter().all(|&b| b == 0.0));

        // 推进到 140ms 出声时刻
        analyzer.flush_due_frames(140);
        let (bars_due, peaks_due) = snap.load();
        let (max_idx, &max_val) = bars_due
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.partial_cmp(b.1).unwrap())
            .unwrap();
        assert!(max_val > 0.5, "1kHz 频段应有明显能量");
        assert!(
            (14..=20).contains(&max_idx),
            "1kHz 应落在对数频带中段，实际 idx={}",
            max_idx
        );
        assert!(peaks_due[max_idx] >= max_val);
    }
}
