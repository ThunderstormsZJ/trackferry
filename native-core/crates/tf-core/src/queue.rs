//! 播放队列模型：顺序、洗牌随机（排除已播历史）、单曲循环、插播下一首、重排、移除与歌单进度持久化记忆。

use std::collections::{HashMap, HashSet};

use crate::error::{TfError, TfResult};
use crate::models::{PlaylistProgress, QueueState, RepeatMode};

/// 播放队列管理器。
#[derive(Debug, Clone)]
pub struct PlayQueue {
    items: Vec<String>,
    current_index: Option<usize>,
    shuffle: bool,
    repeat: RepeatMode,
    played_history: Vec<String>,
    active_playlist_id: Option<String>,
    playlist_progress: HashMap<String, PlaylistProgress>,
    rng_state: u64,
}

impl Default for PlayQueue {
    fn default() -> Self {
        Self::new()
    }
}

impl PlayQueue {
    /// 创建一个空播放队列。
    pub fn new() -> Self {
        Self {
            items: Vec::new(),
            current_index: None,
            shuffle: false,
            repeat: RepeatMode::Off,
            played_history: Vec::new(),
            active_playlist_id: None,
            playlist_progress: HashMap::new(),
            rng_state: 0x9E37_79B9_7F4A_7C15,
        }
    }

    /// 供测试注入确定性随机种子。
    pub fn with_seed(mut self, seed: u64) -> Self {
        self.rng_state = seed.max(1);
        self
    }

    /// 替换整个队列并定位到指定下标（可选绑定歌单 ID，自动恢复历史记忆时可传 start_index）。
    pub fn set_queue(
        &mut self,
        track_ids: Vec<String>,
        start_index: Option<usize>,
        playlist_id: Option<String>,
    ) {
        self.items = track_ids;
        self.played_history.clear();
        self.active_playlist_id = playlist_id;
        self.current_index = if self.items.is_empty() {
            None
        } else {
            let idx = start_index.unwrap_or(0).min(self.items.len() - 1);
            self.record_played(&self.items[idx].clone());
            Some(idx)
        };
    }

    /// 设置随机模式。
    pub fn set_shuffle(&mut self, enabled: bool) {
        self.shuffle = enabled;
    }

    /// 设置循环模式。
    pub fn set_repeat(&mut self, mode: RepeatMode) {
        self.repeat = mode;
    }

    /// 获取当前正在播放的曲目 ID。
    pub fn current_track_id(&self) -> Option<&str> {
        self.current_index
            .and_then(|idx| self.items.get(idx))
            .map(String::as_str)
    }

    /// 插播下一首（紧跟当前曲目之后插入）。
    pub fn play_next(&mut self, track_id: impl Into<String>) {
        let track_id = track_id.into();
        if self.items.is_empty() {
            self.items.push(track_id.clone());
            self.current_index = Some(0);
            self.record_played(&track_id);
            return;
        }
        let insert_at = self
            .current_index
            .map(|i| i + 1)
            .unwrap_or(0)
            .min(self.items.len());
        self.items.insert(insert_at, track_id);
    }

    /// 追加到队列末尾。
    pub fn enqueue(&mut self, track_id: impl Into<String>) {
        let track_id = track_id.into();
        self.items.push(track_id.clone());
        if self.current_index.is_none() {
            self.current_index = Some(0);
            self.record_played(&track_id);
        }
    }

    /// 重排队列项，并保持 `current_index` 始终指向当前播放的曲目。
    pub fn move_item(&mut self, from: usize, to: usize) -> TfResult<()> {
        if from >= self.items.len() || to >= self.items.len() {
            return Err(TfError::InvalidArgument("队列重排索引越界".to_string()));
        }
        if from == to {
            return Ok(());
        }
        let item = self.items.remove(from);
        self.items.insert(to, item);

        if let Some(cur) = self.current_index {
            self.current_index = Some(if cur == from {
                to
            } else if from < cur && cur <= to {
                cur - 1
            } else if to <= cur && cur < from {
                cur + 1
            } else {
                cur
            });
        }
        Ok(())
    }

    /// 从队列移除指定位置曲目。
    pub fn remove_item(&mut self, index: usize) -> TfResult<String> {
        if index >= self.items.len() {
            return Err(TfError::InvalidArgument("队列移除索引越界".to_string()));
        }
        let removed = self.items.remove(index);
        if self.items.is_empty() {
            self.current_index = None;
        } else if let Some(cur) = self.current_index {
            if index < cur {
                self.current_index = Some(cur - 1);
            } else if index == cur {
                self.current_index = Some(cur.min(self.items.len() - 1));
            }
        }
        Ok(removed)
    }

    /// 前进到下一首（随机模式严格排除 `played_history` 中已播曲目，一轮播完后在列表循环模式下自动重置）。
    pub fn advance_next(&mut self, user_triggered: bool) -> Option<String> {
        if self.items.is_empty() {
            return None;
        }
        let cur = self.current_index.unwrap_or(0);

        if self.repeat == RepeatMode::One && !user_triggered {
            return self.items.get(cur).cloned();
        }

        if self.shuffle {
            let played: HashSet<&str> = self.played_history.iter().map(String::as_str).collect();
            let mut candidates: Vec<usize> = self
                .items
                .iter()
                .enumerate()
                .filter(|(idx, id)| *idx != cur && !played.contains(id.as_str()))
                .map(|(idx, _)| idx)
                .collect();

            if candidates.is_empty() {
                if self.repeat == RepeatMode::All || user_triggered {
                    self.played_history.clear();
                    candidates = (0..self.items.len()).filter(|i| *i != cur).collect();
                    if candidates.is_empty() {
                        candidates.push(cur);
                    }
                } else {
                    return None;
                }
            }

            let pick = (self.next_rand() as usize) % candidates.len();
            let next_idx = candidates[pick];
            self.current_index = Some(next_idx);
            let next_id = self.items[next_idx].clone();
            self.record_played(&next_id);
            return Some(next_id);
        }

        let next_idx = if cur + 1 < self.items.len() {
            cur + 1
        } else if self.repeat == RepeatMode::All {
            0
        } else {
            return None;
        };

        self.current_index = Some(next_idx);
        let next_id = self.items[next_idx].clone();
        self.record_played(&next_id);
        Some(next_id)
    }

    /// 返回上一首。
    pub fn step_previous(&mut self) -> Option<String> {
        if self.items.is_empty() {
            return None;
        }
        if self.played_history.len() >= 2 {
            self.played_history.pop();
            if let Some(prev_id) = self.played_history.last().cloned() {
                if let Some(idx) = self.items.iter().position(|id| id == &prev_id) {
                    self.current_index = Some(idx);
                    return Some(prev_id);
                }
            }
        }
        let cur = self.current_index.unwrap_or(0);
        let prev_idx = if cur > 0 {
            cur - 1
        } else if self.repeat == RepeatMode::All {
            self.items.len() - 1
        } else {
            0
        };
        self.current_index = Some(prev_idx);
        self.items.get(prev_idx).cloned()
    }

    /// 记录当前歌单播放进度（用于跨端歌单进度记忆）。
    pub fn remember_playlist_progress(
        &mut self,
        position_ms: u64,
        now_ms: u64,
    ) -> Option<PlaylistProgress> {
        let playlist_id = self.active_playlist_id.clone()?;
        let track_id = self.current_track_id()?.to_string();
        let progress = PlaylistProgress {
            playlist_id: playlist_id.clone(),
            track_id,
            position_ms,
            updated_at_ms: now_ms,
        };
        self.playlist_progress.insert(playlist_id, progress.clone());
        Some(progress)
    }

    /// 查询指定歌单的上次播放进度。
    pub fn get_playlist_progress(&self, playlist_id: &str) -> Option<&PlaylistProgress> {
        self.playlist_progress.get(playlist_id)
    }

    /// 导出可序列化的队列状态快照。
    pub fn snapshot(&self) -> QueueState {
        QueueState {
            items: self.items.clone(),
            current_index: self.current_index,
            shuffle: self.shuffle,
            repeat: self.repeat,
            played_history: self.played_history.clone(),
            active_playlist_id: self.active_playlist_id.clone(),
        }
    }

    fn record_played(&mut self, track_id: &str) {
        if self.played_history.last().map(String::as_str) != Some(track_id) {
            self.played_history.push(track_id.to_string());
        }
    }

    fn next_rand(&mut self) -> u64 {
        // xorshift64*
        let mut x = self.rng_state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        self.rng_state = x;
        x.wrapping_mul(0x2545_F491_4F6C_DD1D)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shuffle_excludes_played_history_until_round_complete() {
        let mut q = PlayQueue::new().with_seed(42);
        q.set_queue(
            vec!["a".into(), "b".into(), "c".into(), "d".into()],
            Some(0),
            Some("pl-1".into()),
        );
        q.set_shuffle(true);
        q.set_repeat(RepeatMode::Off);

        let mut seen = HashSet::new();
        seen.insert(q.current_track_id().unwrap().to_string());

        for _ in 0..3 {
            let next = q.advance_next(false).unwrap();
            assert!(seen.insert(next), "一轮随机内不应重复播放已播曲目");
        }
        assert_eq!(seen.len(), 4);
        // 列表不循环时，一轮播完返回 None
        assert!(q.advance_next(false).is_none());
    }

    #[test]
    fn play_next_move_remove_and_playlist_progress() {
        let mut q = PlayQueue::new();
        q.set_queue(
            vec!["t1".into(), "t2".into(), "t3".into()],
            Some(0),
            Some("pl-night".into()),
        );
        q.play_next("t-urgent");
        assert_eq!(q.snapshot().items, vec!["t1", "t-urgent", "t2", "t3"]);

        q.move_item(3, 1).unwrap();
        assert_eq!(q.snapshot().items, vec!["t1", "t3", "t-urgent", "t2"]);
        assert_eq!(q.current_track_id(), Some("t1"));

        let prog = q
            .remember_playlist_progress(64_500, 1_700_000_000_000)
            .unwrap();
        assert_eq!(prog.track_id, "t1");
        assert_eq!(prog.position_ms, 64_500);
        assert_eq!(
            q.get_playlist_progress("pl-night").unwrap().position_ms,
            64_500
        );

        q.remove_item(1).unwrap();
        assert_eq!(q.snapshot().items, vec!["t1", "t-urgent", "t2"]);
    }
}
