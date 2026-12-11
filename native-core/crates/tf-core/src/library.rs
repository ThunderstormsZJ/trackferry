//! 基于 `rusqlite`（bundled SQLite + FTS5）的本地曲库镜像与离线拼音秒搜引擎。

use std::path::Path;

use rusqlite::{params, Connection, OptionalExtension};

use crate::error::TfResult;
use crate::models::{
    Album, Artist, LibraryStats, LibrarySyncDelta, Playlist, PlaylistProgress, Track,
};
use crate::names::{artist_match, to_simplified};
use crate::pinyin::{to_pinyin_full, to_pinyin_initials, to_pinyin_spaced};

/// 搜索命中结果（含相关性分值与命中来源）。
#[derive(Debug, Clone, PartialEq)]
pub struct SearchHit {
    pub track: Track,
    pub score: i32,
    pub match_reason: String,
}

/// 本地 SQLite 曲库镜像。
pub struct LibraryStore {
    conn: Connection,
}

impl LibraryStore {
    /// 打开磁盘路径上的曲库 SQLite 文件并初始化表结构。
    pub fn open(path: impl AsRef<Path>) -> TfResult<Self> {
        let conn = Connection::open(path)?;
        let store = Self { conn };
        store.init_schema()?;
        Ok(store)
    }

    /// 打开内存曲库（适用于单元测试与免登录临时沙盒）。
    pub fn open_in_memory() -> TfResult<Self> {
        let conn = Connection::open_in_memory()?;
        let store = Self { conn };
        store.init_schema()?;
        Ok(store)
    }

    fn init_schema(&self) -> TfResult<()> {
        self.conn.execute_batch(
            r#"
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;

            CREATE TABLE IF NOT EXISTS meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS tracks (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                artist TEXT NOT NULL,
                artist_id TEXT NOT NULL,
                album TEXT NOT NULL,
                album_id TEXT NOT NULL,
                disc_number INTEGER NOT NULL DEFAULT 0,
                track_number INTEGER NOT NULL DEFAULT 0,
                added_ms INTEGER NOT NULL DEFAULT 0,
                title_lower TEXT NOT NULL,
                artist_lower TEXT NOT NULL,
                album_lower TEXT NOT NULL,
                title_py TEXT NOT NULL,
                title_init TEXT NOT NULL,
                artist_py TEXT NOT NULL,
                artist_init TEXT NOT NULL,
                album_py TEXT NOT NULL,
                album_init TEXT NOT NULL,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS albums (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                artist TEXT NOT NULL,
                added_ms INTEGER NOT NULL DEFAULT 0,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS artists (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS playlists (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                payload_json TEXT NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS tracks_fts USING fts5(
                track_id UNINDEXED,
                title,
                artist,
                album,
                pinyin_text
            );

            CREATE INDEX IF NOT EXISTS idx_tracks_album_id ON tracks(album_id);
            CREATE INDEX IF NOT EXISTS idx_tracks_added_ms ON tracks(added_ms DESC);
            CREATE INDEX IF NOT EXISTS idx_tracks_title_py ON tracks(title_py);
            CREATE INDEX IF NOT EXISTS idx_tracks_title_init ON tracks(title_init);
            CREATE INDEX IF NOT EXISTS idx_tracks_artist_py ON tracks(artist_py);
            CREATE INDEX IF NOT EXISTS idx_tracks_artist_init ON tracks(artist_init);
            CREATE INDEX IF NOT EXISTS idx_albums_added_ms ON albums(added_ms DESC);
            "#,
        )?;
        // 兼容老版本库文件热升级：若旧表缺列则补齐，忽略已存在列报错
        let _ = self.conn.execute(
            "ALTER TABLE tracks ADD COLUMN disc_number INTEGER NOT NULL DEFAULT 0",
            [],
        );
        let _ = self.conn.execute(
            "ALTER TABLE tracks ADD COLUMN track_number INTEGER NOT NULL DEFAULT 0",
            [],
        );
        let _ = self.conn.execute(
            "ALTER TABLE tracks ADD COLUMN added_ms INTEGER NOT NULL DEFAULT 0",
            [],
        );
        let _ = self.conn.execute(
            "ALTER TABLE albums ADD COLUMN added_ms INTEGER NOT NULL DEFAULT 0",
            [],
        );
        Ok(())
    }

    /// 读取当前本地同步版本号。
    pub fn library_version(&self) -> TfResult<u64> {
        let val: Option<String> = self
            .conn
            .query_row(
                "SELECT value FROM meta WHERE key = 'library_version'",
                [],
                |row| row.get(0),
            )
            .optional()?;
        Ok(val.and_then(|s| s.parse::<u64>().ok()).unwrap_or(0))
    }

    /// 读取当前已落库的目录标签（`catalog_tag`）。
    pub fn catalog_tag(&self) -> TfResult<String> {
        let val: Option<String> = self
            .conn
            .query_row(
                "SELECT value FROM meta WHERE key = 'catalog_tag'",
                [],
                |row| row.get(0),
            )
            .optional()?;
        Ok(val.unwrap_or_default())
    }

    /// 返回本地 SQLite 曲库统计摘要。
    pub fn stats(&self) -> TfResult<LibraryStats> {
        let track_count: u64 = self
            .conn
            .query_row("SELECT COUNT(*) FROM tracks", [], |r| r.get::<_, i64>(0))?
            .max(0) as u64;
        let album_count: u64 = self
            .conn
            .query_row("SELECT COUNT(*) FROM albums", [], |r| r.get::<_, i64>(0))?
            .max(0) as u64;
        let artist_count: u64 = self
            .conn
            .query_row("SELECT COUNT(*) FROM artists", [], |r| r.get::<_, i64>(0))?
            .max(0) as u64;
        let playlist_count: u64 = self
            .conn
            .query_row("SELECT COUNT(*) FROM playlists", [], |r| r.get::<_, i64>(0))?
            .max(0) as u64;
        Ok(LibraryStats {
            version: self.library_version()?,
            catalog_tag: self.catalog_tag()?,
            track_count,
            album_count,
            artist_count,
            playlist_count,
        })
    }

    /// 原子应用服务端增量（或全量重置）同步包（默认视为首页）。
    pub fn apply_sync_delta(&mut self, delta: &LibrarySyncDelta) -> TfResult<()> {
        self.apply_sync_page(delta, true)
    }

    /// 支持多页全量同步的落库方法：
    /// - 仅在 `delta.full_reset && is_first_page` 时清空 `tracks`/`tracks_fts`；
    /// - 仅在 `catalog_tag` 变更且非空、或 `upsert_albums/artists` 非空且处于首页全量重置时刷新目录，避免多页翻页时把专辑/歌手清成空；
    /// - 歌手无 `id` 时自动使用 `Artist::effective_id()` 防止空主键撞车；
    /// - 仅在 `!delta.has_more`（全部分页完成）或增量同步时推进 `library_version`。
    pub fn apply_sync_page(
        &mut self,
        delta: &LibrarySyncDelta,
        is_first_page: bool,
    ) -> TfResult<()> {
        let prev_tag = self.catalog_tag().unwrap_or_default();
        let tx = self.conn.transaction()?;

        if delta.full_reset && is_first_page {
            tx.execute_batch("DELETE FROM tracks; DELETE FROM tracks_fts;")?;
            if !delta.upsert_playlists.is_empty() {
                tx.execute("DELETE FROM playlists", [])?;
            }
        }

        // 目录（专辑/歌手）仅在携带新目录数据或 catalog_tag 变化时整体替换，防止后续分页把首包目录洗白
        let catalog_changed = !delta.catalog_tag.is_empty() && delta.catalog_tag != prev_tag;
        if (delta.full_reset && is_first_page && !delta.upsert_albums.is_empty())
            || (catalog_changed && !delta.upsert_albums.is_empty())
        {
            tx.execute("DELETE FROM albums", [])?;
        }
        if (delta.full_reset && is_first_page && !delta.upsert_artists.is_empty())
            || (catalog_changed && !delta.upsert_artists.is_empty())
        {
            tx.execute("DELETE FROM artists", [])?;
        }

        // 删除曲目
        for id in &delta.delete_track_ids {
            tx.prepare_cached("DELETE FROM tracks WHERE id = ?1")?
                .execute(params![id])?;
            tx.prepare_cached("DELETE FROM tracks_fts WHERE track_id = ?1")?
                .execute(params![id])?;
        }

        // 更新或插入曲目并刷新 FTS5、简繁折叠与拼音索引
        for track in &delta.upsert_tracks {
            let cid = track.canonical_id();
            let payload = serde_json::to_string(track)?;
            let title_s = to_simplified(&track.title);
            let artist_s = to_simplified(&track.artist);
            let album_s = to_simplified(&track.album);
            let title_lower = title_s.to_lowercase();
            let artist_lower = artist_s.to_lowercase();
            let album_lower = album_s.to_lowercase();
            let title_py = to_pinyin_full(&title_s);
            let title_init = to_pinyin_initials(&title_s);
            let artist_py = to_pinyin_full(&artist_s);
            let artist_init = to_pinyin_initials(&artist_s);
            let album_py = to_pinyin_full(&album_s);
            let album_init = to_pinyin_initials(&album_s);

            tx.prepare_cached(
                r#"
                INSERT INTO tracks (
                    id, title, artist, artist_id, album, album_id,
                    disc_number, track_number, added_ms,
                    title_lower, artist_lower, album_lower,
                    title_py, title_init, artist_py, artist_init, album_py, album_init,
                    payload_json
                ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19)
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    artist = excluded.artist,
                    artist_id = excluded.artist_id,
                    album = excluded.album,
                    album_id = excluded.album_id,
                    disc_number = excluded.disc_number,
                    track_number = excluded.track_number,
                    added_ms = excluded.added_ms,
                    title_lower = excluded.title_lower,
                    artist_lower = excluded.artist_lower,
                    album_lower = excluded.album_lower,
                    title_py = excluded.title_py,
                    title_init = excluded.title_init,
                    artist_py = excluded.artist_py,
                    artist_init = excluded.artist_init,
                    album_py = excluded.album_py,
                    album_init = excluded.album_init,
                    payload_json = excluded.payload_json
                "#,
            )?
            .execute(params![
                    cid,
                    track.title,
                    track.artist,
                    track.artist_id,
                    track.album,
                    track.album_id,
                    track.disc_number as i64,
                    track.track_number as i64,
                    track.added_ms,
                    title_lower,
                    artist_lower,
                    album_lower,
                    title_py,
                    title_init,
                    artist_py,
                    artist_init,
                    album_py,
                    album_init,
                    payload,
                ])?;

            tx.prepare_cached("DELETE FROM tracks_fts WHERE track_id = ?1")?
                .execute(params![cid])?;
            let pinyin_text = format!(
                "{} {} {} {} {} {} {} {} {}",
                title_py,
                title_init,
                to_pinyin_spaced(&title_s),
                artist_py,
                artist_init,
                to_pinyin_spaced(&artist_s),
                album_py,
                album_init,
                to_pinyin_spaced(&album_s)
            );
            tx.prepare_cached(
                "INSERT INTO tracks_fts (track_id, title, artist, album, pinyin_text) VALUES (?1, ?2, ?3, ?4, ?5)",
            )?
            .execute(params![cid, title_s, artist_s, album_s, pinyin_text])?;
        }

        // 专辑
        for id in &delta.delete_album_ids {
            tx.execute("DELETE FROM albums WHERE id = ?1", params![id])?;
        }
        for album in &delta.upsert_albums {
            let payload = serde_json::to_string(album)?;
            tx.execute(
                "INSERT INTO albums (id, title, artist, added_ms, payload_json) VALUES (?1, ?2, ?3, ?4, ?5)
                 ON CONFLICT(id) DO UPDATE SET title=excluded.title, artist=excluded.artist, added_ms=excluded.added_ms, payload_json=excluded.payload_json",
                params![album.id, album.title, album.artist, album.added_ms, payload],
            )?;
        }

        // 歌手（使用 effective_id() 防止服务端不返回 id 导致全部撞主键 ""）
        for id in &delta.delete_artist_ids {
            tx.execute("DELETE FROM artists WHERE id = ?1", params![id])?;
        }
        for artist in &delta.upsert_artists {
            let aid = artist.effective_id();
            let mut stored = artist.clone();
            if stored.id.trim().is_empty() {
                stored.id = aid.clone();
            }
            let payload = serde_json::to_string(&stored)?;
            tx.execute(
                "INSERT INTO artists (id, name, payload_json) VALUES (?1, ?2, ?3)
                 ON CONFLICT(id) DO UPDATE SET name=excluded.name, payload_json=excluded.payload_json",
                params![aid, stored.name, payload],
            )?;
        }

        // 歌单
        for id in &delta.delete_playlist_ids {
            tx.execute("DELETE FROM playlists WHERE id = ?1", params![id])?;
        }
        for playlist in &delta.upsert_playlists {
            let payload = serde_json::to_string(playlist)?;
            tx.execute(
                "INSERT INTO playlists (id, name, payload_json) VALUES (?1, ?2, ?3)
                 ON CONFLICT(id) DO UPDATE SET name=excluded.name, payload_json=excluded.payload_json",
                params![playlist.id, playlist.name, payload],
            )?;
        }

        if !delta.catalog_tag.is_empty() {
            tx.execute(
                "INSERT INTO meta (key, value) VALUES ('catalog_tag', ?1)
                 ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                params![delta.catalog_tag],
            )?;
        }

        // 仅在全量同步全部收完或增量同步完成时推进版本号，避免中途中断后误以为已同步完成
        if !delta.has_more || !delta.full_reset {
            tx.execute(
                "INSERT INTO meta (key, value) VALUES ('library_version', ?1)
                 ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                params![delta.library_version.to_string()],
            )?;
        }

        tx.commit()?;
        Ok(())
    }

    /// 用服务端 `/api/library/playlists?source=all` 的权威歌单列表整体刷新本地缓存。
    pub fn replace_playlists(&mut self, playlists: &[Playlist]) -> TfResult<()> {
        let tx = self.conn.transaction()?;
        tx.execute("DELETE FROM playlists", [])?;
        for pl in playlists {
            let payload = serde_json::to_string(pl)?;
            tx.execute(
                "INSERT INTO playlists (id, name, payload_json) VALUES (?1, ?2, ?3)
                 ON CONFLICT(id) DO UPDATE SET name=excluded.name, payload_json=excluded.payload_json",
                params![pl.id, pl.name, payload],
            )?;
        }
        tx.commit()?;
        Ok(())
    }

    /// 分页读取曲目（供大曲库 3 万+ 首零卡顿懒加载）。
    pub fn list_tracks_page(&self, offset: usize, limit: usize) -> TfResult<Vec<Track>> {
        let mut stmt = self.conn.prepare(
            "SELECT payload_json FROM tracks ORDER BY added_ms DESC, album, disc_number, track_number, title LIMIT ?1 OFFSET ?2",
        )?;
        let rows = stmt.query_map(params![limit.max(1) as i64, offset as i64], |row| {
            row.get::<_, String>(0)
        })?;
        let mut tracks = Vec::new();
        for item in rows {
            tracks.push(serde_json::from_str(&item?)?);
        }
        Ok(tracks)
    }

    /// 按专辑 ID 索引查询全部曲目（按碟号/曲号排序，毫秒级）。
    pub fn tracks_by_album(&self, album_id: &str) -> TfResult<Vec<Track>> {
        let mut stmt = self.conn.prepare(
            "SELECT payload_json FROM tracks WHERE album_id = ?1 ORDER BY disc_number, track_number, title",
        )?;
        let rows = stmt.query_map(params![album_id], |row| row.get::<_, String>(0))?;
        let mut tracks = Vec::new();
        for item in rows {
            tracks.push(serde_json::from_str(&item?)?);
        }
        Ok(tracks)
    }

    /// 按歌手名精确匹配曲目（使用同源简繁折叠 + 合唱拆词，支持 `陳奕迅`/`周杰伦/温岚`）。
    pub fn tracks_by_artist(&self, artist_name: &str) -> TfResult<Vec<Track>> {
        let want_s = to_simplified(artist_name).to_lowercase();
        let like_pat = format!("%{}%", want_s.trim());
        let mut stmt = self.conn.prepare(
            "SELECT artist, payload_json FROM tracks WHERE artist_lower LIKE ?1 ORDER BY album, disc_number, track_number, title",
        )?;
        let rows = stmt.query_map(params![like_pat], |row| {
            Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
        })?;
        let mut tracks = Vec::new();
        for item in rows {
            let (artist_col, payload) = item?;
            if artist_match(&artist_col, artist_name) {
                tracks.push(serde_json::from_str(&payload)?);
            }
        }
        Ok(tracks)
    }

    /// 获取全部本地镜像曲目。
    pub fn list_tracks(&self) -> TfResult<Vec<Track>> {
        let mut stmt = self
            .conn
            .prepare(
                "SELECT payload_json FROM tracks ORDER BY album, disc_number, track_number, title",
            )
            .or_else(|_| {
                self.conn
                    .prepare("SELECT payload_json FROM tracks ORDER BY album, title")
            })?;
        let rows = stmt.query_map([], |row| row.get::<_, String>(0))?;
        let mut tracks = Vec::new();
        for item in rows {
            tracks.push(serde_json::from_str(&item?)?);
        }
        Ok(tracks)
    }

    /// 按 ID 获取单首曲目。
    pub fn get_track(&self, track_id: &str) -> TfResult<Option<Track>> {
        let payload: Option<String> = self
            .conn
            .query_row(
                "SELECT payload_json FROM tracks WHERE id = ?1",
                params![track_id],
                |row| row.get(0),
            )
            .optional()?;
        match payload {
            Some(raw) => Ok(Some(serde_json::from_str(&raw)?)),
            None => Ok(None),
        }
    }

    /// 获取全部专辑。
    pub fn list_albums(&self) -> TfResult<Vec<Album>> {
        let mut stmt = self
            .conn
            .prepare("SELECT payload_json FROM albums ORDER BY title")?;
        let rows = stmt.query_map([], |row| row.get::<_, String>(0))?;
        let mut albums = Vec::new();
        for item in rows {
            albums.push(serde_json::from_str(&item?)?);
        }
        Ok(albums)
    }

    /// 获取全部歌手。
    pub fn list_artists(&self) -> TfResult<Vec<Artist>> {
        let mut stmt = self
            .conn
            .prepare("SELECT payload_json FROM artists ORDER BY name")?;
        let rows = stmt.query_map([], |row| row.get::<_, String>(0))?;
        let mut artists = Vec::new();
        for item in rows {
            artists.push(serde_json::from_str(&item?)?);
        }
        Ok(artists)
    }

    /// 获取全部歌单。
    pub fn list_playlists(&self) -> TfResult<Vec<Playlist>> {
        let mut stmt = self
            .conn
            .prepare("SELECT payload_json FROM playlists ORDER BY name")?;
        let rows = stmt.query_map([], |row| row.get::<_, String>(0))?;
        let mut playlists = Vec::new();
        for item in rows {
            playlists.push(serde_json::from_str(&item?)?);
        }
        Ok(playlists)
    }

    /// 更新本地镜像中的歌单播放进度记忆。
    pub fn update_playlist_progress(&self, progress: &PlaylistProgress) -> TfResult<()> {
        let existing: Option<String> = self
            .conn
            .query_row(
                "SELECT payload_json FROM playlists WHERE id = ?1",
                params![progress.playlist_id],
                |row| row.get(0),
            )
            .optional()?;
        if let Some(raw) = existing {
            let mut playlist: Playlist = serde_json::from_str(&raw)?;
            playlist.progress = Some(progress.clone());
            playlist.updated_at_ms = progress.updated_at_ms;
            let updated = serde_json::to_string(&playlist)?;
            self.conn.execute(
                "UPDATE playlists SET payload_json = ?1 WHERE id = ?2",
                params![updated, progress.playlist_id],
            )?;
        }
        Ok(())
    }

    /// 离线全文 + 汉字拼音 + 首字母秒搜，并按相关性排序。
    ///
    /// 支持示例：`"夜曲"`、`"yequ"`、`"yq"`、`"周杰伦"`、`"zjl"`、`"夜渡"`、`"ydsq"`。
    pub fn search_tracks(&self, query: &str, limit: usize) -> TfResult<Vec<SearchHit>> {
        let trimmed = query.trim();
        if trimmed.is_empty() {
            return Ok(Vec::new());
        }

        let q_simplified = to_simplified(trimmed);
        let q_lower = q_simplified.to_lowercase();
        let q_compact: String = q_lower.chars().filter(|c| !c.is_whitespace()).collect();
        let q_py = to_pinyin_full(&q_simplified);
        let like_pattern = format!("%{}%", q_compact);
        let py_like = format!("%{}%", q_py);

        // 先通过 SQLite 索引与 LIKE / FTS5 快速召回候选集
        let mut stmt = self.conn.prepare(
            r#"
            SELECT
                title_lower, artist_lower, album_lower,
                title_py, title_init, artist_py, artist_init, album_py, album_init,
                payload_json
            FROM tracks
            WHERE title_lower LIKE ?1
               OR artist_lower LIKE ?1
               OR album_lower LIKE ?1
               OR title_py LIKE ?2
               OR title_init LIKE ?1
               OR artist_py LIKE ?2
               OR artist_init LIKE ?1
               OR album_py LIKE ?2
               OR album_init LIKE ?1
            "#,
        )?;

        let rows = stmt.query_map(params![like_pattern, py_like], |row| {
            Ok((
                row.get::<_, String>(0)?,
                row.get::<_, String>(1)?,
                row.get::<_, String>(2)?,
                row.get::<_, String>(3)?,
                row.get::<_, String>(4)?,
                row.get::<_, String>(5)?,
                row.get::<_, String>(6)?,
                row.get::<_, String>(7)?,
                row.get::<_, String>(8)?,
                row.get::<_, String>(9)?,
            ))
        })?;

        let mut hits: Vec<SearchHit> = Vec::new();
        for row in rows {
            let (
                title_l,
                artist_l,
                album_l,
                title_py,
                title_init,
                artist_py,
                artist_init,
                album_py,
                album_init,
                payload,
            ) = row?;

            let (score, reason) = score_candidate(
                &q_compact,
                &q_py,
                &title_l,
                &artist_l,
                &album_l,
                &title_py,
                &title_init,
                &artist_py,
                &artist_init,
                &album_py,
                &album_init,
            );

            if score > 0 {
                let track: Track = serde_json::from_str(&payload)?;
                hits.push(SearchHit {
                    track,
                    score,
                    match_reason: reason.to_string(),
                });
            }
        }

        hits.sort_by(|a, b| {
            b.score
                .cmp(&a.score)
                .then_with(|| a.track.title.cmp(&b.track.title))
        });
        hits.truncate(limit.max(1));
        Ok(hits)
    }
}

#[allow(clippy::too_many_arguments)]
fn score_candidate(
    q: &str,
    q_py: &str,
    title_l: &str,
    artist_l: &str,
    album_l: &str,
    title_py: &str,
    title_init: &str,
    artist_py: &str,
    artist_init: &str,
    album_py: &str,
    album_init: &str,
) -> (i32, &'static str) {
    if title_l == q {
        return (1000, "title_exact");
    }
    if title_l.starts_with(q) {
        return (920, "title_prefix");
    }
    if !q_py.is_empty() && title_py == q_py {
        return (880, "title_pinyin_exact");
    }
    if title_init == q {
        return (860, "title_initials_exact");
    }
    if artist_l == q {
        return (840, "artist_exact");
    }
    if !q_py.is_empty() && artist_py == q_py {
        return (820, "artist_pinyin_exact");
    }
    if artist_init == q {
        return (800, "artist_initials_exact");
    }
    if title_l.contains(q) {
        return (760, "title_contains");
    }
    if !q_py.is_empty() && title_py.starts_with(q_py) {
        return (720, "title_pinyin_prefix");
    }
    if title_init.starts_with(q) {
        return (700, "title_initials_prefix");
    }
    if artist_l.contains(q)
        || (!q_py.is_empty() && artist_py.contains(q_py))
        || artist_init.contains(q)
    {
        return (640, "artist_match");
    }
    if album_l.contains(q)
        || (!q_py.is_empty() && album_py.contains(q_py))
        || album_init.contains(q)
    {
        return (540, "album_match");
    }
    if (!q_py.is_empty() && title_py.contains(q_py)) || title_init.contains(q) {
        return (500, "title_pinyin_contains");
    }
    (0, "none")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_track(id: &str, title: &str, artist: &str, album: &str) -> Track {
        Track {
            id: id.to_string(),
            title: title.to_string(),
            artist: artist.to_string(),
            artist_id: format!("art-{}", artist),
            album: album.to_string(),
            album_id: format!("alb-{}", album),
            duration_ms: 218_000,
            track_number: 1,
            disc_number: 1,
            year: Some(2005),
            codec: "FLAC".to_string(),
            bitrate_kbps: 980,
            sample_rate: 44100,
            bit_depth: 16,
            channels: 2,
            cover_url: None,
            cover_palette: None,
            replay_gain_track_db: Some(-6.2),
            replay_gain_album_db: Some(-6.0),
            replay_gain_peak: Some(0.95),
            is_instrumental: false,
            is_favorite: false,
            style_tag: None,
            ..Default::default()
        }
    }

    #[test]
    fn incremental_sync_and_offline_pinyin_search() {
        let mut store = LibraryStore::open_in_memory().unwrap();
        let delta1 = LibrarySyncDelta {
            library_version: 10,
            latest_version: 10,
            full_reset: true,
            has_more: false,
            next_cursor: 0,
            catalog_tag: "cat-v1".to_string(),
            upsert_tracks: vec![
                sample_track("t1", "夜曲", "周杰伦", "十一月的萧邦"),
                sample_track("t2", "晴天", "周杰伦", "叶惠美"),
                sample_track("t3", "夜渡深青", "苏墨白", "海风电台"),
            ],
            delete_track_ids: vec![],
            upsert_albums: vec![],
            delete_album_ids: vec![],
            upsert_artists: vec![],
            delete_artist_ids: vec![],
            upsert_playlists: vec![],
            delete_playlist_ids: vec![],
        };
        store.apply_sync_delta(&delta1).unwrap();
        assert_eq!(store.library_version().unwrap(), 10);

        // 汉字精确搜索
        let hits = store.search_tracks("夜曲", 10).unwrap();
        assert_eq!(hits[0].track.id, "t1");
        assert_eq!(hits[0].match_reason, "title_exact");

        // 全拼搜索
        let hits_py = store.search_tracks("yequ", 10).unwrap();
        assert_eq!(hits_py[0].track.id, "t1");

        // 首字母搜索
        let hits_init = store.search_tracks("yq", 10).unwrap();
        assert_eq!(hits_init[0].track.id, "t1");

        // 歌手首字母搜索
        let hits_zjl = store.search_tracks("zjl", 10).unwrap();
        assert_eq!(hits_zjl.len(), 2);

        // 增量删除与版本号推进
        let delta2 = LibrarySyncDelta {
            library_version: 11,
            latest_version: 11,
            full_reset: false,
            has_more: false,
            next_cursor: 0,
            catalog_tag: String::new(),
            upsert_tracks: vec![],
            delete_track_ids: vec!["t2".to_string()],
            upsert_albums: vec![],
            delete_album_ids: vec![],
            upsert_artists: vec![],
            delete_artist_ids: vec![],
            upsert_playlists: vec![],
            delete_playlist_ids: vec![],
        };
        store.apply_sync_delta(&delta2).unwrap();
        assert_eq!(store.library_version().unwrap(), 11);
        assert_eq!(store.search_tracks("zjl", 10).unwrap().len(), 1);
    }

    #[test]
    fn multipage_sync_preserves_catalog_and_matches_traditional_artists() {
        let mut store = LibraryStore::open_in_memory().unwrap();
        let page1 = LibrarySyncDelta {
            library_version: 20,
            full_reset: true,
            has_more: true,
            next_cursor: 100,
            catalog_tag: "tag-20".to_string(),
            upsert_tracks: vec![sample_track("1", "富士山下", "陳奕迅", "What's Going On")],
            upsert_artists: vec![
                Artist {
                    name: "陈奕迅".into(),
                    track_count: 1,
                    album_count: 1,
                    ..Default::default()
                },
                Artist {
                    name: "周杰伦".into(),
                    track_count: 1,
                    album_count: 1,
                    ..Default::default()
                },
            ],
            upsert_albums: vec![Album {
                id: "alb-1".into(),
                title: "What's Going On".into(),
                artist: "陳奕迅".into(),
                track_count: 1,
                added_ms: 1000,
                ..Default::default()
            }],
            ..Default::default()
        };
        store.apply_sync_page(&page1, true).unwrap();
        // 分页未完前版本号不推进
        assert_eq!(store.library_version().unwrap(), 0);
        // 两位无 id 的歌手不会撞空主键
        assert_eq!(store.list_artists().unwrap().len(), 2);

        let page2 = LibrarySyncDelta {
            library_version: 20,
            full_reset: true,
            has_more: false,
            next_cursor: 0,
            catalog_tag: String::new(),
            upsert_tracks: vec![sample_track("2", "屋顶", "周杰倫 / 溫嵐", "叶惠美")],
            ..Default::default()
        };
        store.apply_sync_page(&page2, false).unwrap();
        assert_eq!(store.library_version().unwrap(), 20);
        assert_eq!(store.stats().unwrap().track_count, 2);
        assert_eq!(store.stats().unwrap().artist_count, 2);
        assert_eq!(store.stats().unwrap().album_count, 1);

        // 繁简互搜与合唱歌手匹配
        assert_eq!(store.tracks_by_artist("陈奕迅").unwrap().len(), 1);
        assert_eq!(store.tracks_by_artist("温岚").unwrap().len(), 1);
        assert_eq!(store.search_tracks("陈奕迅", 10).unwrap().len(), 1);
        assert_eq!(store.search_tracks("屋頂", 10).unwrap().len(), 1);
    }
}
