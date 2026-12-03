# 榜单与发现

给「发现」页准备的数据来源。这一版还没有这一页，文档先把接口和坑记下来——这些地址改得比代码勤，记一次省一轮摸索。

全部实测于 2026-12-03，匿名请求、不带任何登录态。

---

## 一、三家都能免费拿到

| 平台 | 拿什么 | 结果 |
| --- | --- | --- |
| 网易云 | 歌单（榜单其实是歌单） | 热歌榜 200 首 |
| 酷狗 | 榜单 `rankid` | TOP500 共 500 首 |
| 酷我 | 榜单 `bang id` | 热歌榜（`num` 是总数） |

咪咕没有可用的榜单接口：`music.migu.cn/v3/api/*` 一律 301 跳单页应用，`pc/bmw/playlist/*` 报 `299997`。歌单**搜索**能用，详情与曲目拿不到，列表点进去是空的，所以不做。

---

## 二、逐家接口

### 网易云：榜单就是歌单

```
GET https://music.163.com/api/v6/playlist/detail?id=<歌单 id>
Referer: https://music.163.com/
```

返回 `playlist.tracks`（前 10 条带完整信息）与 `playlist.trackIds`（全部 id）。

| 字段 | 含义 |
| --- | --- |
| `tracks[].id` | 歌曲 id，`R_SO_4_<id>` 就是评论接口要的那个 |
| `tracks[].name` | 歌名 |
| `tracks[].dt` | 时长，毫秒 |
| `tracks[].ar[].name` | 歌手 |
| `tracks[].al.name` / `.picUrl` | 专辑与封面（`http://`，要转 https） |
| `trackIds[]` | 全部曲目 id，但**不带元信息** |

**坑**：`detail` 一次只给 10 条完整曲目，要拿全得再按 `trackIds` 逐个或批量查 `/api/song/detail?ids=[...]`。做榜单列表时通常只显示前 10 条 + 总数，够用。

已有的榜单歌单 id：

```
原创榜  2884035      热歌榜  3778678
新歌榜  3779629      飙升榜  19723756
```

### 酷狗：`rankid` + 页码

```
GET http://mobilecdn.kugou.com/api/v3/rank/song?rankid=<id>&page=<1 基>&pagesize=<n>&format=json
```

返回 `data.total` 与 `data.info[]`。

| 字段 | 含义 |
| --- | --- |
| `hash` | 解析用的主键 |
| `filename` | `歌手 - 歌名`，一个字段两样都在 |
| `songname` | 歌名 |
| `singername` | **常为 null**，别指望它 |
| `duration` | 秒 |
| `album_id` / `album_audio_id` | 专辑与音频 id |
| `320hash` | 高码率版本 hash |

**坑一：必须用 `http`。** 同一个接口走 `https` 返回空 body，不报错，就是不给你东西。

**坑二：`singername` 可能是 null**，歌手要从 `filename` 里切。

```go
// 正确的取法
artist, title := "", f.Filename
if i := strings.Index(f.Filename, " - "); i > 0 {
    artist, title = f.Filename[:i], f.Filename[i+3:]
}
```

已有 rankid：

```
网络热歌榜  82831     TOP500      8888
新歌榜      74534     飙升榜      6666
```

**坑三：`page` 是 1 基**（`page=1` 是第 1 页），对外若用条目偏移做游标，换算 `page = floor(cursor/30) + 1`。

### 酷我：`bang` + 0 基页码

```
GET https://kbangserver.kuwo.cn/ksong.s?from=pc&fmt=json&pn=<0 基>&rn=<n>&type=bang&data=content&id=<bang id>
```

返回 `name`（榜单名）、`num`（总数）、`musiclist[]`。

| 字段 | 含义 |
| --- | --- |
| `id` | 歌曲 rid，`MUSIC_<id>` |
| `name` / `artist` / `album` | 元信息，都是干净的字段 |
| `duration` | 秒（字符串） |
| `formats` | 可用格式 |

**坑：`pn` 是 0 基页码**，`pn=0` 是第 1 页。换算 `pn = floor(cursor/30)`。

已有 bang id：

```
热歌榜  16     畅销榜  145
新歌榜  17     飙升榜  93
```

封面是 `http://img1.kuwo.cn/...`，要转 https。

---

## 三、跨家通用的坑

### 封面转 https

三家给的封面地址都是 `http://`。网页会被混合内容策略拦，iOS 端 ATS 直接拦。取出来一律替换协议头。

### 分页语义不统一

```
网易云  不用翻页（一次给 10 条 + 全部 id）
酷狗    page  1 基页码
酷我    pn    0 基页码
```

对外统一成**条目偏移当游标**，各平台自己换算。别把这三种语义漏到接口外面去，不然前端要写三套翻页。

### 接口会死

已经确认失效的（2026-12）：

```
musicserver.haitangw.cc             APP_UPGRADE_REQUIRED
c.wwwweb.top/music/url              410
Meting 公共实例                     不通
```

所以每个平台的上游地址都要能单独换掉，不要写死在调用链里。

---

## 四、建议的实现形状

跟现有 `internal/online` 保持一致的接口，但**只读、不做解析**：

```go
// Chart 是一家平台的榜单。
type Chart interface {
    Name() string                              // kuwo / kugou / migu / netease
    Sections() []Section                       // 这家有哪几个榜
    List(ctx context.Context, s Section, cursor int) ([]Candidate, int, error)
}

type Section struct {
    Key   string // hotSongs / newSongs / soaringSongs / recommendedSongs
    ID    string // 各平台的榜单编号，见上面
    Title string
}
```

`Candidate` 复用现有的那套，这样榜单里的歌点一下就能走已有的解析链（平台自己 → 脚本 → 免登录地址），不用另写一条路。

缓存：榜单变化慢，按 `(平台, 分区)` 缓存 30 分钟足够。别每次翻页都往上打。

---

## 五、还没做的

- 发现页本身（接口调研到此为止）；
- 歌单（不是榜单）：网易云与酷我的歌单广场能拿，酷狗的歌单列表从部分出口被 `Access Deny`；
- 咪咕的发现：接口全线不通，不做。
