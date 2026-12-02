# 飞牛应用包

把 TrackFerry 打成飞牛 fnOS 的 `.fpk`，在应用中心里一键装、一键起停。

```
./build.sh            编双架构并打包（未签名，自用/侧载）
./build.sh --sign     用开发者证书签（上架应用中心）
```

产物：本目录下的 `trackferry.fpk`。

---

## 为什么不用 Docker

同一件事有两种做法：

| | Docker 项目 | 直接跑程序（这个包） |
|---|---|---|
| 声明方式 | `config/resource` 里写 `docker-project` | `app/server/` 放可执行文件 |
| 谁管进程 | 应用中心拉起容器 | `cmd/main` 自己起、自己看 |
| 装机体积 | 拉镜像（几十 MB 起） | 包自带，24 MB |
| 网络 | 要映射端口 | 就是宿主网络，音箱取歌不用转 |
| 宿主的 ffmpeg | 用不上 | 能用上 |

TrackFerry 是单个静态二进制（`CGO_ENABLED=0`，SQLite 用纯 Go 的 modernc 实现），
没有运行时依赖，所以直接跑更划算。代价是进程管理要自己写，见下面的 `cmd/main`。

---

## 目录结构

```
fnos-app/
├── manifest                应用元数据：名字、版本、平台、端口
├── ICON.PNG                64×64，应用中心列表图标
├── ICON_256.PNG            256×256，详情页图标
├── config/
│   ├── privilege           以哪个用户运行
│   └── resource            声明共享目录
├── app/
│   ├── server/             程序本体（构建产物，不进 Git）
│   │   ├── trackferry-amd64
│   │   └── trackferry-arm64
│   └── ui/
│       ├── config          桌面图标定义
│       └── images/         桌面图标 64 / 256
├── cmd/                    生命周期脚本，见下
├── wizard/                 四份向导表单，见下
├── build.sh                编译 + 打包
└── .gitignore              app/server、*.fpk 不进仓库
```

---

## 构建

```bash
# 需要：Go、fnpack
curl -L https://static2.fnnas.com/fnpack/fnpack-1.3.3-darwin-arm64 -o /usr/local/bin/fnpack
chmod +x /usr/local/bin/fnpack

./build.sh
```

脚本做三件事：

1. 读仓库根的 `VERSION`，连同 `git rev-parse --short HEAD` 一起塞进 `-ldflags`：

   ```
   -X main.version=1.14.0 -X main.commit=27fd2f0 -X main.repo=madrays/trackferry
   ```

   漏了这一步，装到机器上 `trackferry version` 会显示 `dev (unknown)`，
  应用页里的版本号也跟着错。

2. 两次编译：

   ```bash
   CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build ...
   CGO_ENABLED=0 GOOS=linux GOARCH=arm64 go build ...
   ```

3. 把 `manifest` 的 `version=` 改成 `VERSION` 的值，然后 `fnpack build`。

**为什么两个架构打在同一个包里**：飞牛的设备 x86（N100、J4125）和 ARM
（RK3588、橙子）都常见，让用户在安装前先搞清楚自己的架构不现实。
`platform=all` 一份装遍，`cmd/main` 运行时按 `uname -m` 挑。代价是包大 44 MB。

**签名**：`fnpack build` 不带 `--nosign` 时会找开发者证书，没有就失败。
自用侧载用 `--nosign` 即可，飞牛会给一个"本地调试"的警告但能装。
上架应用中心必须用官方签发的证书：

```bash
fnpack cert import -key ./developer.key -crt ./developer.crt
./build.sh --sign
```

---

## manifest 关键字段

```ini
appname=trackferry              # 唯一标识，也决定 /var/apps/trackferry
version=1.14.0                  # build.sh 会跟着 VERSION 改
display_name=TrackFerry         # 应用中心显示的名字
platform=all                    # 包里有 x86 与 ARM 两套程序
source=thirdparty
service_port=18561              # 网页端口，电视端固定 +1
checkport=false                 # 端口检查自己在 cmd/main 里做，要给出具体提示
ctl_stop=true                   # 让用户能启停
disable_authorization_path=false # 需要「授权目录」，缓存目录靠它
desktop_uidir=ui
desktop_applaunchname=trackferry.Application
```

---

## 四份向导

| 文件 | 何时出现 | 收集什么 |
|---|---|---|
| `wizard/install` | 安装时 | `wizard_cache_dir`（必填） |
| `wizard/upgrade` | 升级时 | 无，只说明数据会保留 |
| `wizard/uninstall` | 卸载时 | `wizard_delete_data`（保留 / 删除） |
| `wizard/config` | 设置页 | `wizard_cache_dir` |

字段值会变成同名环境变量交给 `cmd/` 下的脚本，所以字段名改动等于改接口。

**能用的标签只有 `<b>` 和 `<br>`**。`<div style="...">` 会被飞牛的渲染器
连同样式一起剥掉，只剩纯文本——想做层次就靠 emoji、全角空格缩进和分隔线。

**没有目录选择器**。字段类型只有 text / password / radio / checkbox /
select / switch / tips，所以缓存目录只能手填路径。想要图形化选，只能在
「应用设置 → 授权目录」里做，向导里给指引。

**布尔值要用 radio**。`switch` 类型配 `initValue: false` 会被 fnpack 判为非法：

```
Packing failed. File "uninstall" is not valid due to JSON format or content validation failure.
```

改成 `radio` + 字符串 `"true"` / `"false"` 才过。

---

## 生命周期脚本

| 脚本 | 职责 |
|---|---|
| `install_init` | 装之前，无操作 |
| `install_callback` | 装之后，无操作 |
| `upgrade_init` / `upgrade_callback` | 升级前后，无操作（数据都在应用目录里，无需迁移） |
| `uninstall_init` | 卸载前，无操作 |
| `uninstall_callback` | 停进程；按 `wizard_delete_data` 决定是否删数据 |
| `config_init` / `config_callback` | 配置变更前后，无操作 |
| **`main`** | `start` / `stop` / `status` / `config`，真正干活的地方 |

`main` 里做四件事：

**1. 端口写死，不做顺延**

```bash
PORT="${TRIM_SERVICE_PORT:-18561}"
TVPORT=$((PORT + 1))          # 18562
port_busy "$PORT" && die_user "端口 18561 已被别的程序占用……"
```

桌面图标、音箱取歌地址、电视连接端口都在安装时定死。装完偷偷换一个，
只会让用户以为应用坏了——宁可安装失败并说清是哪个端口被占。

**2. 起进程并降权**

以 `root` 安装时用 `setpriv` / `runuser` 切到 `TRIM_USERNAME`；已经是普通用户
就直接 `setsid nohup`。数据目录的属主不是 root 才允许启动，否则明确报错。

**3. 渲染配置并写初始化码说明**

```yaml
data_dir: "<TRIM_PKGVAR>/data"
public_base_url: "http://<探测到的局域网 IP>:18561"
takeover_speakers:
  - "*"
```

音箱访问地址只在**首次**写进配置作为初始值；之后以页面里改的为准
（存在设置的 `public_url`，优先于配置文件）。

初始化码写到「应用文件」共享目录的 `初始化码.txt`，设好密码后自动改成
"已经设置过"；也可以在页面上直接看到。

**4. 缓存目录搬迁（软链）**

```bash
for d in mp3 cache thumbs netcovers; do
    ln -sfn "$cache_root/$d" "$DATA_DIR/$d"
done
```

程序眼里路径没变，实际落在用户选的盘上。**建不出来不阻止启动**——
退回应用目录并在日志里写清该去哪儿授权：

```
[WARN] 缓存目录用不了：/vol1/1000/Cache/trackferry
       多半是没给权限。到「应用设置 → 授权目录」把它加进去（读写），再重启应用。
       这次缓存仍放在应用目录：/var/apps/trackferry/var/data
```

**日志轮转**：`app.log` 超过 20 MB 只留最后 4000 行。服务端每个请求写一行，
不轮转会慢慢吃掉一块盘。

---

## 缓存目录与授权

这是装完之后唯一需要用户额外动手的地方。

```
应用设置 → 授权目录 → 添加 /vol1/1000/Cache/trackferry → 权限选「读写」→ 重启应用
```

**为什么必须授权**：`config/privilege` 里是 `run-as: package`，程序以专用用户
`trackferry` 运行，对 `/vol1/1000/...` 这类属于 UID 1000 的目录没有写权限。

**做对了的标志**：重启后日志里出现

```
缓存目录：/vol1/1000/Cache/trackferry
```

**没授权会怎样**：程序照常运行，缓存留在 `var/data` 下，占系统盘，
卸载时被一起删掉。

---

## 常见问题

**装完打不开页面**
先看「应用文件 → 初始化码.txt」，里面写着实际使用的地址与端口。
端口被占时应用会启动失败，日志里明确写是哪个端口。

**音箱答应了却不出声**
音箱取歌地址不对。到「设置 → 音箱从哪里取歌」确认它是**音箱能打开的地址**：
局域网内就是 NAS 的 IP，外网要填反代后的完整网址，并且那个网址要能从公网
访问到 TrackFerry（只代理网页、没代理音频流，会出现连得上却没声音）。

**升级后提示端口被占用**
旧进程没退干净。应用中心点一次「停止」再「启动」。

**忘了管理密码**

```bash
/var/apps/trackferry/target/server/trackferry-$(uname -m) reset-admin
```

**设置页里找不到"检查更新"**
正常。这个装法的升级归应用中心管，程序内的自更新是关的，理由见下面「更新」一节。

**和 Docker 版能不能共存**
不能同时跑——都占 18561。换过来时先 `docker stop trackferry && docker rm trackferry`。
数据不会自动搬：要保留就先备份 Docker 那边的 `data/`，装好后复制到
`/var/apps/trackferry/var/data/`。

---

## 更新

**能检查，但不能在这里安装**——安装归应用中心。

「设置 → 关于」会照常去 GitHub 看有没有新版本，发现了就这样说：

```
有新版本 1.15.0，当前是 1.14.0。
这个版本由应用中心安装，升级也走应用中心：在应用中心找到 TrackFerry 点「更新」。数据不会动。
```

不会给你一个点一下就换版本的按钮——换了会出事：

```
镜像是容器时代的产物：更新包下载到 <data>/update，下次启动由它接管，镜像不动。
这个包里程序就在 app/server/ 下，由应用中心管。
要是还开着自更新，就会出现「应用中心显示 1.14，实际在跑 1.15 的残留二进制」，
两边看到的版本永远对不上。
```

实现上靠一个环境变量，`cmd/main` 启动时设：

```bash
export TRACKFERRY_PACKAGED=1
```

程序看到它就只做三件事：检查、报告、把 `installable` 置为 `false`，不挂安装器。

### 迁移过来时的一个坑

如果 `data/` 是从 Docker 版复制来的，里面可能留着 `update/installed.json`。
程序启动时看到它、并且记录的版本更新，就会**让位给那份下载过的二进制**——
跑的不是包里这份，应用中心也管不到。

`cmd/main` 因此在每次启动时清掉这个记录：

```bash
if [ -f "${DATA_DIR}/update/installed.json" ]; then
    rm -f "${DATA_DIR}/update/installed.json"
    log "删掉了 data/update 里的旧更新记录：这个装法的升级由应用中心负责"
fi
```

### 两条路的对照

| | 谁负责升级 | 「关于」里会说什么 |
|---|---|---|
| Docker 部署 | 程序自己（下载到 `data/update`，下次启动接管） | 有新版本，并给一个「更新」按钮 |
| 飞牛应用包 | 应用中心（换 `app/server/` 里的文件） | 有新版本，请到应用中心更新 |

### 版本号

`manifest` 的 `version` 与仓库根的 `VERSION` 由 `build.sh` 保持一致，
程序里的 `main.version` 也来自同一个值。所以三处永远是同一个数字：

```
VERSION              1.14.0
manifest version=    1.14.0
trackferry version   1.14.0（commit 也写进去）
```

升级时数据全部保留：管理密码、小米账号关联、曲库索引、音箱设置，以及你授权出去的缓存目录。

---

## 卸载

`wizard/uninstall` 里让用户选：

- **保留**（默认）：管理密码、音箱设置、曲库索引都留着，重装接着用
- **删除**：`var/` 整个删掉，重装等于全新

两种情况都不动：音乐文件（本来就没复制）、用户选的缓存目录、小米账号关联。

---

## 与 Docker 部署的关系

两条路互不干扰，但**不能同时跑**——都占 18561。从 Docker 换到这个包时：

```bash
docker stop trackferry && docker rm trackferry
```

数据不会自动搬过去。要保留的话先备份 `data/`，装好后复制到
`/var/apps/trackferry/var/data/`。
