# 安卓应用壳

把 TrackFerry 装成一个独立的应用：没有地址栏，没有工具栏，剩下的只有页面本身。

```bash
cd android-twa
./gradlew :app:assembleRelease
# 产物 app/build/outputs/apk/release/app-release.apk
```

首次打开填一次服务器地址，之后直接进。

---

## 它到底是什么

不是原生界面，也不是「受信任的网页活动」（TWA）。是**系统 Chrome WebView 装着一个网页**：

```
Activity 全屏
└── WebView  ← 加载 http://<你的 NAS>:18561/
```

渲染引擎是设备上的 Chrome WebView，与主屏 PWA 同一个内核。页面里的
`navigator.mediaSession` 照样生效，所以锁屏和通知栏的播放控制不需要另搭一层桥。

---

## 为什么不用 TWA

TWA 能让页面跑在没有地址栏的独立进程里，但它有条硬要求：Android 会去
`https://<你的域名>/.well-known/assetlinks.json` 校验"这个站点属于这个签名的应用"。
校验不过就退回带工具栏的样子。

那份文件必须由**每个部署者自己的服务器**提供。写进服务端镜像等于替所有用户
决定他们的签名指纹，不合适；让用户手工放文件又不叫开箱即用。

WebView 这条路绕开了整件事：没有校验，也就没有工具栏。

**代价**：内核比 Chrome 稍旧（跟着系统 WebView 走），没有 Chrome 那样的多进程
隔离与最新的合成优化。日常使用差别不大，极端场景（大量毛玻璃、复杂 Canvas）
会更容易掉帧。

---

## 目录结构

```
android-twa/
├── app/src/main/
│   ├── AndroidManifest.xml
│   ├── java/com/trackferry/app/
│   │   ├── ConnectActivity.kt   首次打开：填服务器地址并验证连通
│   │   ├── WebActivity.kt       网页层：全屏 WebView + 返回键
│   │   ├── Server.kt            地址的规整与保存（只有这一个设置）
│   │   └── KeepAliveService.kt  切后台时的前台服务，防止声音被掐断
│   └── res/                     字符串、主题、图标
├── app/build.gradle.kts
├── build.gradle.kts
├── settings.gradle.kts
└── gradle/wrapper/              只留 jar 与 properties
```

---

## 构建

**环境**：JDK 17、Android SDK（`compileSdk 36`）、`minSdk 23`。

`local.properties` 里的 SDK 路径不进仓库，本机生成：

```properties
sdk.dir=/Users/you/Library/Android/sdk
```

**签名**：凭据放在仓库根的 `.private/`，不进 Git：

```properties
# .private/trackferry-app.properties
storeFile=trackferry-app.jks
storePassword=...
keyAlias=trackferry
keyPassword=...
```

没有这个文件时 release 构建出来是未签名的，装不上。

```bash
./gradlew :app:assembleRelease
apksigner verify --print-certs app/build/outputs/apk/release/app-release.apk
```

**只出 arm64**（飞牛/多数手机都够，包小一半）：

```kotlin
android {
    defaultConfig {
        ndk { abiFilters += "arm64-v8a" }
    }
}
```

---

## 首次使用

```
打开应用
  ↓
输入服务器地址：10.10.1.18:18561
  ↓  探一下 /healthz/live
进入网页
  ↓  之后每次直接进
```

地址的规整规则（`Server.normalize`）：

| 你填的 | 变成 |
|---|---|
| `10.10.1.18` | `http://10.10.1.18` |
| `10.10.1.18:18561` | `http://10.10.1.18:18561` |
| `https://nas.example.com` | 原样 |

不写协议一律补 `http://`——局域网里没有证书是常态。

想换地址：菜单里只有一项「换个地址」，清掉重填。

---

## 后台播放

WebView 里的声音在没有前台服务时，会被系统在几十秒内断掉。所以：

```kotlin
override fun onStop()  { KeepAliveService.start(this) }   // 切后台
override fun onStart() { KeepAliveService.stop(this) }    // 回前台
```

服务挂一个**低优先级、静音**的通知（`IMPORTANCE_MIN`），只用来告诉系统
"这个应用还在干活"，不抢媒体通知的位置——媒体通知由页面自己的
`mediaSession` 发。

需要的权限：

```xml
<uses-permission android:name="android.permission.FOREGROUND_SERVICE" />
<uses-permission android:name="android.permission.FOREGROUND_SERVICE_MEDIA_PLAYBACK" />
<uses-permission android:name="android.permission.POST_NOTIFICATIONS" />
```

---

## 已知限制

**模拟器里很卡**
电脑上的安卓模拟器（含 WSA）是软件渲染，没有 GPU 加速。任何 WebView 应用
在那里都卡，包括微信内置浏览器。流畅度只能在真机上判断。

**老设备的 WebView**
Android 8 以下的系统 WebView 可能停在 Chrome 60 左右，现代 CSS 会缺。
这个壳没有做降级检测。

**没有原生能力**
除了"换个地址"，没有原生界面。文件下载、通知、分享都走网页自身。

**iOS 不适用**
后台播放是系统级限制，换个壳也解决不了，那条路只有真写一个 iOS App。

---

## 与主屏 PWA 的差别

| | 主屏 PWA | 这个壳 |
|---|---|---|
| 启动入口 | 浏览器主屏图标 | 独立应用 |
| 任务栈 | 混在浏览器里 | 最近任务里单独一张卡 |
| 后台播放 | 受浏览器策略约束 | 前台服务保活 |
| 引擎 | Chrome | 系统 WebView |
| 需要 Chrome | 是 | 否（有更稳，没有也能用系统的） |

---

## 调试

```bash
# 看应用日志
adb logcat | grep -i trackferry

# 网页层的 console.log
# 手机开启 USB 调试 → 电脑打开 chrome://inspect → 选中这个 WebView
```

`WebActivity` 在页面加载完成后注入一条样式，把所有 `backdrop-filter`
关掉。页面里有十几处毛玻璃（`.glass`、`.sheet`、底栏），在 Chrome 里
有专门的合成优化，在 WebView 里代价明显。只关模糊、保留原本的半透明底色，
视觉几乎不变，滚动立刻顺一些。

想改这个行为，找 `WebActivity.FAST_PAINT`。
