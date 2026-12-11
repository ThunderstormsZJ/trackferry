# 安卓原生端测试交接手册

> 适用范围：`android-native/`（纯原生 Jetpack Compose + Media3 客户端，最低支持 Android 8.0 / API 26，重点兼容 Android 9 / API 28 至 Android 16）。
> 原则：**分发给测试或用户一律使用 Release 包**（Debug 包未开启 R8 与 Compose 生产优化，帧率与启动耗时不代表正式版）；自动化测试仅允许连本地假服务，严禁在测试或截图中包含真实凭据、内网地址或个人曲库信息。

---

## 1. 环境准备

macOS 本地构建与运行单测需显式指定 JDK 17 与 Android SDK：

```sh
export JAVA_HOME=/opt/homebrew/opt/openjdk@17/libexec/openjdk.jdk/Contents/Home
export PATH="$JAVA_HOME/bin:$PATH"
export ANDROID_HOME="$HOME/Library/Android/sdk"
```

首次检出或修改 `tf-core` 后，使用 Android NDK、`cargo-ndk` 和下列 Rust 目标重新生成 JNI 库。请在仓库根目录运行以下命令。

```sh
rustup target add aarch64-linux-android armv7-linux-androideabi x86_64-linux-android
(
  cd native-core
  cargo ndk -P 26 -t arm64-v8a -t armeabi-v7a -t x86_64 \
    -o ../android-native/app/src/main/jniLibs build --release --locked -p tf-core
)
```

构建 Release APK 前，确认 `jniLibs` 的三个 ABI 目录各有一份 `libtf_core.so`。这些二进制由源码生成，本地 JVM 单测可以在没有 JNI 库的情况下走 Kotlin 回退。

---

## 2. 自动化校验门槛（每次改动必跑）

在仓库根目录依次执行以下校验，全部通过后再进入真机/模拟器安装验收：

```sh
# 1. 硬编码颜色与尺寸防倒退检查（只减不增）
node design/parity/literals.mjs

# 2. Android 单元测试 + Debug 编译 + Release 构建（含 R8 混淆与 lintVitalRelease）
cd android-native
./gradlew testDebugUnitTest compileDebugKotlin assembleRelease

# 3. 全仓后端与 Web 校验（如有跨端联动改动必跑）
cd ..
go vet ./... && go test -race ./...
(cd web && npm test && npm run build)
```

### 2.1 现有核心测试套件

测试位于 `android-native/app/src/test/java/com/trackferry/nativeapp/`：

| 测试文件 | 覆盖内容 |
| --- | --- |
| `Android9CompatTest.kt` | Robolectric `@Config(sdk = [28])` 专项验证：Android 9 启动 `MainActivity`、`DeviceTierDetector`、`TfHaptics`、`AudioDspController` 懒挂载、水面与封面倒影、首页/曲库/缺歌胶囊渲染零异常 |
| `SpecParityTest.kt` | 对照 `design/parity/spec.json` 在 `412×915` 视口逐元素校验位置、尺寸、圆角、字号、字重、行高与内边距 |
| `player/PerformanceGuardsTest.kt` | 校验播放时钟推进期间低频 `PlaybackSnapshot` 零变动，防止顶层根树高频重组 |
| `integration/EndToEndClientTest.kt` | 连本地假服务验证 `/api/client/v1/*` 鉴权、同步、流播放与缓存流程 |
| `network/ClientApiServiceTest.kt` / `RouteSelectorTest.kt` | 接口序列化、路由选路与降级测试 |
| `player/PlaybackStoreTest.kt` / `AudioDspControllerTest.kt` | 队列状态、播放模式、10 段 EQ 预设与自动防削波前级测试 |
| `data/SandboxAndEqTest.kt` / `SwitchingRepositoryTest.kt` | 沙盒模式与正式模式热切换测试 |
| `core/LyricsParserTest.kt` / `PinyinSearchTest.kt` | 歌词解析（含逐字/翻译/间奏）与拼音检索测试 |

### 2.2 静态 API 兼容检查（按需）

```sh
cd android-native && ./gradlew :app:lintDebug
```

HTML 报告输出在 `android-native/app/build/reports/lint-results-debug.html`，重点核查是否存在 `NewApi`、`InlinedApi` 与资源位置（`IconLocation`）告警。

---

## 3. 构建产物与安装

- **正式测试包（推荐）**：`android-native/app/build/outputs/apk/release/app-release.apk`
- **调试包（仅开发调试）**：`android-native/app/build/outputs/apk/debug/app-debug.apk`
- **包名**：`com.trackferry.nativeapp`
- **入口 Activity**：`com.trackferry.nativeapp/.MainActivity`

### 3.1 本机 USB 真机 ADB 安装与冷启动

```sh
adb install -r android-native/app/build/outputs/apk/release/app-release.apk
# Android 13+ 如需脚本自动验收通知栏，可预先授予通知权限（人工测试应通过弹窗确认）
adb shell pm grant com.trackferry.nativeapp android.permission.POST_NOTIFICATIONS
adb logcat -c
adb shell am force-stop com.trackferry.nativeapp
adb shell am start -n com.trackferry.nativeapp/.MainActivity
```

### 3.2 远程 Windows（MuMu 模拟器）控制流程

当开发机为 macOS、模拟器运行在远程 Windows 宿主机时，设置 `TF_WINDOWS_HOST` 为测试机的 SSH 别名。以下示例使用 **PowerShell 5.1**。

> **注意点**：
> 1. 远程默认 shell 是 PowerShell 5.1，**不支持 `&&`**，多条命令必须用分号 `;` 串联；
> 2. MuMu 自带 ADB 路径为 `D:\MuMuPlayer\nx_main\adb.exe`，实例序列号一般为 `emulator-5554`（如连不上先跑 `adb devices` 确认端口）；
> 3. `scp` 会将安装包传到远程当前用户的家目录，安装时用相对路径 `.\tf-release.apk`；
> 4. 下述命令均只使用 SSH 别名，不写死真实 IP 或凭据。

#### （1）传包、覆盖安装、清日志并冷启动

```sh
: "${TF_WINDOWS_HOST:?请先设置 Windows 测试机的 SSH 别名}"
scp android-native/app/build/outputs/apk/release/app-release.apk "${TF_WINDOWS_HOST}:tf-release.apk"

ssh "$TF_WINDOWS_HOST" '$adb="D:\MuMuPlayer\nx_main\adb.exe"; & $adb -s emulator-5554 install -r .\tf-release.apk; & $adb -s emulator-5554 shell pm grant com.trackferry.nativeapp android.permission.POST_NOTIFICATIONS 2>$null; & $adb -s emulator-5554 logcat -c; & $adb -s emulator-5554 shell am force-stop com.trackferry.nativeapp; & $adb -s emulator-5554 shell am start -n com.trackferry.nativeapp/.MainActivity'
```

#### （2）常用触控坐标（竖屏 `1440×2560` 参考）

先用 `adb shell wm size` 确认分辨率；在默认 `1440×2560` 竖屏下常用坐标如下：

| 控件 | 坐标 `(x, y)` | 用途 |
| --- | --- | --- |
| 首页居中「播放 / 暂停」键 | `(720, 1880)` | 起播 / 停声验收 |
| 底栏「此刻」Tab | `(210, 2410)` | 返回首页舞台 |
| 底栏「曲库」Tab | `(440, 2410)` | 检查封面墙与「缺歌 N」胶囊 |
| 底栏「榜单」Tab | `(660, 2410)` | 检查平台图标与榜单列表 |
| 底栏「更多」Tab | `(890, 2410)` | 检查设置入口与子页 |
| 右下角圆形「搜索」球 | `(1250, 2410)` | 点按进搜索，长按验零灰方块 |

常用模拟事件：
- 点击：`& $adb -s emulator-5554 shell input tap 720 1880`
- 长按不松（测试按压态零方块）：`& $adb -s emulator-5554 shell input swipe 1250 2410 1250 2410 1200`
- 退回桌面（进入后台播放）：`& $adb -s emulator-5554 shell input keyevent 3`
- 蓝牙/系统「下一首」：`& $adb -s emulator-5554 shell input keyevent 87`
- 蓝牙/系统「播放/暂停」：`& $adb -s emulator-5554 shell input keyevent 85`
- 下拉 / 收起通知栏：`& $adb -s emulator-5554 shell cmd statusbar expand-notifications` / `collapse`

#### （3）一键冷启动 + 切页截屏 + 帧耗时与崩溃巡检

```sh
ssh "$TF_WINDOWS_HOST" '$adb="D:\MuMuPlayer\nx_main\adb.exe"; & $adb -s emulator-5554 logcat -c; & $adb -s emulator-5554 shell am force-stop com.trackferry.nativeapp; & $adb -s emulator-5554 shell am start -n com.trackferry.nativeapp/.MainActivity; Start-Sleep -Milliseconds 350; & $adb -s emulator-5554 shell screencap -p /sdcard/tf_splash.png; Start-Sleep -Seconds 2; & $adb -s emulator-5554 shell dumpsys gfxinfo com.trackferry.nativeapp reset; & $adb -s emulator-5554 shell screencap -p /sdcard/tf_home.png; & $adb -s emulator-5554 shell input tap 720 1880; Start-Sleep -Seconds 3; & $adb -s emulator-5554 shell input tap 440 2410; Start-Sleep -Seconds 2; & $adb -s emulator-5554 shell screencap -p /sdcard/tf_lib.png; & $adb -s emulator-5554 shell input tap 660 2410; Start-Sleep -Seconds 2; & $adb -s emulator-5554 shell screencap -p /sdcard/tf_charts.png; & $adb -s emulator-5554 shell input tap 890 2410; Start-Sleep -Seconds 2; & $adb -s emulator-5554 shell screencap -p /sdcard/tf_more.png; & $adb -s emulator-5554 shell dumpsys gfxinfo com.trackferry.nativeapp; echo "=== CRASH CHECK ==="; & $adb -s emulator-5554 logcat -d -s AndroidRuntime:E'
```

#### （4）将截屏拉回 Mac 本地审阅（放临时目录，勿提交进仓库）

```sh
mkdir -p /tmp/tf-shots
ssh "$TF_WINDOWS_HOST" '$adb="D:\MuMuPlayer\nx_main\adb.exe"; & $adb -s emulator-5554 pull /sdcard/tf_splash.png .; & $adb -s emulator-5554 pull /sdcard/tf_home.png .; & $adb -s emulator-5554 pull /sdcard/tf_lib.png .; & $adb -s emulator-5554 pull /sdcard/tf_charts.png .; & $adb -s emulator-5554 pull /sdcard/tf_more.png .'
scp "${TF_WINDOWS_HOST}:tf_splash.png" "${TF_WINDOWS_HOST}:tf_home.png" \
  "${TF_WINDOWS_HOST}:tf_lib.png" "${TF_WINDOWS_HOST}:tf_charts.png" \
  "${TF_WINDOWS_HOST}:tf_more.png" /tmp/tf-shots/
```

---

## 4. 四项运行态诊断命令（抓崩溃、掉帧、停声、锁屏）

### 4.1 崩溃检查（必须无输出）

```sh
adb logcat -d -s AndroidRuntime:E
```

### 4.2 帧耗时与显存诊断（掉帧验收）

```sh
# 1. 重置统计
adb shell dumpsys gfxinfo com.trackferry.nativeapp reset

# 2. 在设备上播放音乐、切换 4–5 个 Tab、快速滑动曲库与榜单约 10–15 秒

# 3. 导出统计
adb shell dumpsys gfxinfo com.trackferry.nativeapp
```

重点观察指标：
- `Janky frames`：目标 `< 1%`；
- `90th / 99th percentile`：目标稳态 `≤ 10ms / ≤ 16ms`（高刷机越低越好）；
- `GPU Caches -> Image -> Texture`：正常应在个位数 MB（资源均在 `drawable-nodpi/`，不应出现数十 MB 放大纹理）；
- `Total GPU memory usage`：常规 4 页浏览应在 `~45 MB` 左右。

### 4.3 暂停停声与单声道诊断（排查幽灵声道）

```sh
adb shell dumpsys audio | grep -A 3 "com.trackferry.nativeapp"
```

验收标准：
- 全进程仅存在 **1 条** `AudioTrack` 实例；
- 播放时显示活跃/出声状态，点击暂停后立刻变为 `state:paused`，且扬声器无残留出声。

### 4.4 后台播放与锁屏 / 蓝牙播控诊断

```sh
# 1. 在 App 内起播后按 Home 键退回桌面
adb shell input keyevent 3

# 2. 核查系统媒体会话（应为 PLAYING(3)，metadata 含歌名/歌手，actions 含上下曲与拖动）
adb shell dumpsys media_session | grep -E "trackferry|state=|actions=|metadata:"

# 3. 下拉通知栏核查封面、歌名、进度条与 上一首 / 暂停 / 下一首 按钮
adb shell cmd statusbar expand-notifications
adb shell screencap -p /sdcard/tf_notif.png

# 4. 模拟蓝牙/线控切歌与暂停，再次检查 media_session 歌名是否切换且保持播放
adb shell input keyevent 87   # KEYCODE_MEDIA_NEXT（下一首）
sleep 2
adb shell dumpsys media_session | grep -E "trackferry|state=|metadata:"
adb shell input keyevent 85   # KEYCODE_MEDIA_PLAY_PAUSE（播放/暂停）
```

---

## 5. 真机人工验收检查表

| 分类 | 验收步骤 | 通过标准 |
| --- | --- | --- |
| **冷启动与开幕动画** | 强杀进程后点击桌面图标冷启动；随后切后台再切回前台 | 第 0 帧无纯黑屏（直接衔接深青水墨与锦鲤）；居中锦鲤跃起 + 三层青金涟漪 + `TrackFerry / 渡歌入耳` 约 0.8s 溶入主舞台；热切回前台不重复播放启动动画 |
| **点击零方块反馈** | 依次点按右下角圆形搜索球、右上角「缺歌 N」、顶栏主题胶囊、播放/暂停、歌单与设置列表行 | **严禁出现任何灰黑色矩形方块**；所有按钮仅呈现克制的弹性微缩放按压反馈，松手回弹 |
| **播控与进度条** | 分别在沙盒模式与真实服务端点播、暂停、拖动小鱼进度条、切歌、切播放模式 | 点击暂停音频立刻停止；拖动松手定位准确不回弹；暂停或切走「此刻」Tab 后小鱼停止耗电游动 |
| **歌词与热评气泡** | 播放带歌词/译文/间奏/热评的曲目，调节歌词偏移、字号、译文开关，点击热评气泡 | 逐行滚动平滑、前奏/间奏呼吸点不重叠；点击热评气泡暂停上浮并全宽展开，点空白处恢复；切走 Tab 后后台不掉帧 |
| **后台与锁屏控件** | 起播后退回桌面、锁屏、下拉通知栏、测试拔耳机/断开蓝牙与锁屏按钮 | 后台持续稳定播放；通知栏与锁屏显示高清封面（无图曲自动渲染水花艺术封面）、歌名歌手、动态进度条；上一首/暂停/下一首、拖动进度、拔耳机暂停全部生效；Android 13+ 首次启动弹出通知权限申请 |
| **曲库与大列表性能** | 切至「曲库」浏览封面墙，快速滑动曲库/歌单/榜单/搜索列表，测试底栏滚动收缩 | 封面墙 3 行流畅漂移不卡顿不 OOM；大列表滑动跟手不掉帧；向下滑动时底栏丝滑收缩、上滑展开 |
| **布局对齐与四主题** | 依次切换夜渡深青 / 墨曜 / 晨雾青 / 素笺暖白 4 套主题，检查顶栏胶囊、缺歌胶囊、歌词工具条、关于与同路人 | 状态栏与导航栏图标随深浅色自动反色；「缺歌 N」与「歌词工具条」图标文案严格垂直居中；无文字裁切或溢出 |
| **Android 9 专项** | 在 Android 9（API 28）真机或模拟器完整走一遍冷启动、切 5 页、起播、暂停、开 EQ 切预设、进设置与关于页 | 全程零闪退、零 OOM；默认直出模式不提前挂硬件 DSP，开启 EQ 切预设走稳定 `Equalizer` 不爆音不崩溃 |
| **真实服务端联调** | 配对连接测试服务端，验证曲库/歌单/网易云同步、在线搜索分页、音箱/电视接力与远控、流转与日志 SSE、AI 试听、闹钟预检、Hooks、更新检查 | 所有读写接口与后端契约一致，无 400/500 报错；断网或切回沙盒不崩 |

---

## 6. 缺陷反馈模板（测出问题时请附齐）

如在真机复现崩溃、掉帧或界面异常，请连同以下信息一起记录：

1. **机型与系统版本**：品牌型号、Android 版本（如 Android 9 / API 28）、刷新率（60/90/120Hz）
2. **安装包类型**：确认安装的是 `app-release.apk` 及版本号（见设置 → 关于）
3. **复现路径**：沙盒模式还是连接服务端、具体操作步骤
4. **崩溃日志 / 性能快照**：
   - 崩溃：`adb logcat -d -s AndroidRuntime:E`（若为原生层崩溃补抓 `adb logcat -d -s DEBUG:F libc:F`）
   - 掉帧：复现前后 `adb shell dumpsys gfxinfo com.trackferry.nativeapp` 输出
   - 界面异常：虚构数据或沙盒模式下的截图（注意隐藏真实地址与账号信息）

---

## 7. 交接注意事项

- **严禁提交隐私数据**：`.private/`、`data/`、真实内网地址、设备标识与真实用户对话不得进入仓库或测试截图。
- **字面量基线维护**：若验证通过且确认不再回退，可在合入前执行 `node design/parity/literals.mjs --write` 锁紧写死尺寸基线。
- **提交流程**：完整提交规范（中文 `类型：内容`，32 字以内，正文用 `git commit -F` 写入）见仓库根目录 `CONTRIBUTING.md`。
