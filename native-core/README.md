# native-core

安卓和 Windows 原生客户端共用的 Rust 核心，一处实现、两端调用。

| crate | 做什么 | 谁在用 |
| --- | --- | --- |
| `tf-core` | 原生客户端接口 `/api/client/v1/*`、设备令牌、增量曲库同步（SQLite 镜像）、播放队列与策略、发布签名校验 | 安卓（JNI）、Windows（P/Invoke） |
| `tf-audio-desktop` | WASAPI 音频引擎：Symphonia 解码、缓冲、按 Range 续传 | Windows |
| `tf-cli` | 命令行验证工具，调试核心库和音频引擎用 | 开发 |

C 头文件在 `include/`。`testdata/policy_cases.json` 是客户端策略的共享用例：`tf-core` 的测试读它，Windows 打包时也会跑一遍。

```sh
cargo test --workspace --locked
```
