# 安卓原生端丝滑度优化方案

> 依据：2026-12-10 对 `android-native` 源码的走查（未上真机 profile，设备上的帧数据待第 0 步实测补上）。
> 目标：120Hz 机型上常用操作**零掉帧**，手指拖动与画面零延迟跟随，静止时零耗电。

## 一句话结论

卡顿主要不是“效果太多”，而是三件事叠在一起：

1. **发出去的是 debug 包**，Compose 在 debug 下比 release 慢数倍，且没开 R8、没有基线配置文件。
2. **播放进度每 33–120ms 让整棵界面树重组一次**：进度写在根状态里，`MainApp` 读它，再把它当参数传给每一页；保活的后台页也一起重组。
3. **每帧都在做的隐形工作**：曲库封面墙的无限动画在组合阶段读值（切走后仍每帧重组）；毛玻璃的模糊源里含每帧变化的水面，导致 33 处玻璃表面每帧重新模糊；歌词每一行各自一个离屏模糊层。

前两条修完，体感就会从“卡”变成“顺”；第三条决定能不能做到“毫无卡顿”。

---

## 第 0 步：先能量，再动手（约 1 天）

没有数字就没法说“毫无卡顿”，也没法防倒退。

- 新建 `:benchmark` 模块（Macrobenchmark + `FrameTimingMetric` / `StartupTimingMetric`），固定 5 个场景：
  1. 冷启动到首页可交互
  2. 曲库快速滑动（沙盒数据扩到 2000 首、300 张专辑）
  3. 首页播放中静置 10 秒（考察后台重组和耗电）
  4. 打开歌词页、手指拖动歌词
  5. 底栏切 4 个页面 + 上拉/下拉播放面板
- 应用内接 `JankStats`，“设置 → 性能”里加一个调试浮层：实时掉帧率、最近 30 秒最慢的 5 帧。
- 调试包开 `StrictMode`（磁盘/网络读写在主线程直接闪屏报出）。
- 用 Layout Inspector 的重组计数、`-P plugin:androidx.compose.compiler.plugins.kotlin:reportsDestination` 产出稳定性报告，存档作对照。
- 参照机：一台 120Hz 中端机（如 Redmi Note 系列）+ 一台 Android 10 的 4GB 老机。

**验收线**（之后每一步都要跑一遍对比）：

| 指标 | 目标 |
| --- | --- |
| 帧耗时 P90 / P99（120Hz 机） | ≤ 8ms / ≤ 12ms |
| 掉帧率（场景 2、4、5） | < 1% |
| 播放中静置时 `MainApp` 重组次数 | 0（换歌、切换播放状态时才允许） |
| 冷启动到首页可交互 | < 600ms（中端机） |

---

## 第 1 步：发版构建（半天，收益最大）

`app/build.gradle.kts` 现状：release `isMinifyEnabled = false`，没有签名配置，测试和用户手里都是 `app-debug.apk`。

- release 开 `isMinifyEnabled = true`、`isShrinkResources = true`，补 `proguard-rules.pro`（Media3、OkHttp、Glance、Coil 的 keep 规则）。
- 配置正式签名（密钥放 `.private/`，不进仓库），以后只分发 release 包；debug 包在关于页标红“调试版，性能不代表正式版”。
- 加 `androidx.profileinstaller` + Baseline Profile 模块（`androidx.baselineprofile` 插件），用第 0 步的 5 个场景生成基线配置与启动配置文件。首帧和首次滑动的卡顿主要靠它消除。
- 依赖升级：Compose BOM、`lifecycle` 到 2.9+、Haze 到最新（新版支持 `inputScale` 降采样模糊，见第 4 步）。

## 第 2 步：拆开高频状态（2–3 天，解决“整页在抖”）

**现状**：`PlaybackController` 的时钟循环每 33ms（显示频谱时）或 120ms 调一次 `store.reconcileClock()`，重写整个 `PlaybackSnapshot`；`MainApp.kt:140` 用 `collectAsState()` 读它，再把 `playback` 传给 `HomeScreen`、各页和面板。于是全树按 8–30Hz 重组，后台保活的页面也不例外（`KeepAliveTabSlot` 只跳过布局，不跳过组合）。频谱同理，每帧新建 `FloatArray` 作为参数传给 `HomeScreen`。

**改法**：

1. **进度不再放进快照。** `PlaybackSnapshot` 只保留低频字段（当前曲、播放/暂停、队列、音质、输出端……）。进度改为一个“锚点”：`PlaybackClock(anchorPosMs, anchorUptimeMs, speed, isPlaying)`，只在播放、暂停、拖动、换歌时变化。
2. **任何显示进度的地方自己按帧插值**：`fun positionAt(frameNanos) = anchorPos + (frameNanos/1e6 - anchorUptime) * speed`。在 `drawBehind`/`Canvas`/`graphicsLayer`/`offset {}` 这些**绘制或布局阶段**的 lambda 里读，不在组合阶段读。进度条、时间文字、鱼形进度条都按屏幕刷新率走，120Hz 机上就是 120 帧连续，不再是每 120ms 跳一格。
3. **时钟循环只做校准**：每秒拿一次 `player.currentPosition` 修正锚点（偏差超过 80ms 才写），不再按墙钟累加 `dt`。
4. **歌词当前行**用 `derivedStateOf` 或在 `snapshotFlow` 里算出“当前行号”，只有行号变化才触发重组；卡拉 OK 逐字进度改成在 `drawWithContent` 里用渐变画笔遮罩，读插值后的位置，不重组。
5. **频谱**放进不触发重组的环形缓冲，Canvas 读一个“帧号”状态来失效重绘；不再作为参数往下传。
6. **只把需要的字段往下传**：页面参数改成具体字段（`isPlaying`、`currentTrack`）或 `() -> T` lambda；模型类加 `@Immutable`，列表改 `kotlinx.collections.immutable` 的 `ImmutableList`，按稳定性报告清零不稳定参数。
7. **后台页冻结**：`KeepAliveTabSlot` 外包一层 `CompositionLocal` 的 `isTabActive`，后台页不订阅高频流、暂停所有无限动画（见第 3 步）。

验收：场景 3 中 `MainApp` 和各页重组计数为 0；进度条在 120Hz 机上逐帧连续。

## 第 3 步：清掉每帧的隐形工作（2 天）

| 位置 | 问题 | 改法 |
| --- | --- | --- |
| `LibraryScreen.kt:691` 封面墙漂移 | `progress` 在组合阶段读，三行封面每帧重组；页面保活后切走仍在跑 | 读值挪进 `offset { }` lambda；`isTabActive` 为假或页面不可见时停止动画 |
| `HomeScreen.kt` 间奏/播放环/迷你波形、`Sheets.kt` 队列均衡器、`PartnersScreen` 轨道、`MoreSubPages` 两处 | 9 处 `rememberInfiniteTransition`，需逐个核对是否组合阶段读值、是否不可见仍在跑 | 统一规则：无限动画只在绘制阶段读值，只在可见且播放时运行 |
| `HomeScreen.kt:1149` 评论气泡 | 每帧 `withFrameNanos` 里改 `mutableStateListOf`，触发列表重组 | 气泡位置在绘制阶段由 `elapsed` 计算；列表只在新增/移除时变化 |
| `HomeScreen.kt:961` 歌词每行 | 每行一个 `Animatable` + `LaunchedEffect` + `animateColorAsState`，换行时几十个协程同时启动 | 只为可视窗口（当前行 ±6）创建动画；颜色用一个共享进度在绘制阶段 `lerp` |
| `PlaybackController.kt:442` 小组件推送 | 时钟循环整个跑在 `Dispatchers.Main`，每 1.5s 还在主线程查歌词 `lastOrNull` 全表扫描 | 复用第 2 步算出的当前行号；推送只在歌词行变化时发 |

## 第 4 步：毛玻璃与水面（2–3 天，决定上限）

**现状**：`MainApp.kt:258` 的 `hazeSource` 包住了**水面 + 全部页面内容**；水面在首页以 60fps 变化，于是每一处 `LiquidGlassSurface`（共 33 处调用）每帧都要重新采样和模糊。歌词每行再叠一个 `Modifier.blur` 离屏层（`HomeScreen.kt:1021`）。

1. **模糊源分层**：水面单独一层，不进 `hazeSource`；玻璃只模糊页面内容。首页底栏下方的水面用“静态模糊快照 + 低频（≤10fps）更新”替代逐帧模糊，视觉上几乎无差。
2. **限制实时模糊的数量**：同屏最多 3 个真模糊（底栏、迷你播放条、当前打开的面板）；列表项、卡片、胶囊按钮一律用预调好的半透明填充 + 高光边（视觉对齐 `tokens.json` 的 `glassFill`）。
3. **降采样**：Haze 升级后设 `inputScale = 0.33–0.5`，模糊半径同步缩小，GPU 开销降一个量级。
4. **滑动中降级**：列表滚动、面板拖动期间（`isScrollInProgress`）玻璃临时改为静态填充，松手后 150ms 渐回。
5. **歌词模糊**：半径量化成 3 档，同档的行合并到一个 `graphicsLayer { renderEffect }` 容器里（每档一个离屏层，而不是每行一个）；自由滚动和波浪动画期间关掉模糊。
6. **水面着色器**：
   - 在半分辨率的离屏层画，再放大（水面本就是柔和渐变，肉眼看不出）；
   - `waterFps` 跟随屏幕刷新率：120Hz 机上跑 60 帧即可，但插值时间用帧时间，避免与 UI 动画拍频；
   - 手指触摸水面（涟漪）时临时升到满帧，空闲 3 秒后回落。
7. **性能档自动降级**：`DeviceTierDetector` 只看内存和系统版本，改为启动后用 JankStats 实测 2 秒，掉帧率 > 3% 自动降一档并提示一次。

## 第 5 步：跟手（2 天）

- **所有拖动位移在布局/绘制阶段生效**：面板、底栏镜片、进度拖动统一用 `Modifier.offset { }` / `graphicsLayer`，`pointerInput` 里只写 `mutableFloatStateOf`，不触发重组（`LiquidGlass.kt:268` 已是这样，其他拖动逐个对齐）。
- **面板改用 `AnchoredDraggable`**：手指在哪面板就在哪，松手按速度决定开合，用 `JellyPhysics` 的弹簧收尾，速度连续不跳变。
- **进度条拖动**：拖动时本地直接显示手指位置，松手才 `seek`；`pendingSeekTargetMs` 期间不让校准回写把滑块拽回去。
- **预测性返回**（Android 14+）：开 `android:enableOnBackInvokedCallback`，面板和子页跟随返回手势缩放，与 iOS 风格一致。
- **触感**：`TfHaptics` 调用放到 `pointerInput` 回调里同步触发，不经过协程调度。

## 第 6 步：列表与图片（1–2 天）

- `LibraryScreen.kt:1076/1173/1268`、`SearchScreen.kt:280` 的 `items()` 补 `key` 和 `contentType`；`chunked(2)` 的两列改用 `LazyVerticalGrid`，不再在 `item` 里手排 `Row`。
- 9 处 `verticalScroll` 核对：超过一屏的列表一律改 Lazy。
- Coil：列表缩略图显式 `size()`（按像素给 160 档），关闭列表项 `crossfade`（已在内存缓存的不淡入）；滚动时预取下一屏封面；封面墙用 160 小图。
- 曲库数据的过滤、拼音匹配、排序放 `Dispatchers.Default`，结果用 `derivedStateOf` 缓存，输入搜索词时防抖 120ms。

## 第 7 步：长期防倒退（与 `design/parity` 同一思路，强约束）

- **基准门槛**：第 0 步的 Macrobenchmark 结果存成 `android-native/perf-baseline.json`，发版前跑；P90 帧耗时或掉帧率比基线差 10% 以上拒绝发版。
- **重组计数测试**：Robolectric + compose-ui-test，模拟播放 3 秒，断言根节点与各页重组次数为 0（用一个 `RecompositionCounter` 修饰符记数）。
- **代码规则检查**（加进 `design/parity/literals.mjs` 同类脚本，提交钩子里跑，只许减不许增）：
  - 组合阶段读 `positionMs` / `spectrum` / 无限动画值；
  - Lazy 列表项内使用 `Modifier.blur` 或 `LiquidGlassSurface`；
  - `items(` 不带 `key =`；
  - `collectAsState()` 在 `MainApp` 里新增订阅。
- **只发 release**：发版脚本拒绝打包 debug APK。

---

## 排期与预期

| 步骤 | 工作量 | 预期体感 |
| --- | --- | --- |
| 0 量测 | 1 天 | 拿到基线数字 |
| 1 发版构建 | 0.5 天 | 整体流畅度明显提升，首次滑动不再卡 |
| 2 拆高频状态 | 2–3 天 | 播放时整页抖动、点按迟钝消失；进度条丝滑 |
| 3 清每帧工作 | 2 天 | 曲库页、首页长时间使用不发热、不越来越卡 |
| 4 玻璃与水面 | 2–3 天 | 首页、面板开合达到满帧 |
| 5 跟手 | 2 天 | 拖动零延迟、松手弹性自然 |
| 6 列表与图片 | 1–2 天 | 大曲库快速滑动不掉帧 |
| 7 防倒退 | 1–2 天 | 以后不会再退回去 |

合计约 2–2.5 周。建议严格按 0 → 1 → 2 的顺序：1、2 两步做完先发一个测试版给反馈用户，确认方向，再做 3–6。

## 未核实

- 未在真机上 profile，上述判断全部来自源码。第 0 步的数字可能会调整 3–6 步的优先级。
- `MoreSubPages.kt`（9000 行）、`Sheets.kt` 只抽查了动画与模糊部分，未逐行审阅。
- 不清楚用户安装的是不是 `app-debug.apk`：如果是，第 1 步单独就能解决大部分投诉，建议先确认。
