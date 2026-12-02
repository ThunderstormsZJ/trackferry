#!/bin/bash
# 打一个飞牛应用包。
#
# 程序本身不进仓库（44 MB 的两个架构，每次发版都会变），由这里现编：
#   ./build.sh            编 x86_64 与 ARM64，再打 fpk
#   ./build.sh --sign     用 .private 里的开发者证书签（上架用）
#
# 没装 fnpack 的话先下载：
#   curl -L https://static2.fnnas.com/fnpack/fnpack-1.3.3-darwin-arm64 -o /usr/local/bin/fnpack
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/.." && pwd)"
version="$(tr -d '[:space:]' < "$root/VERSION")"
commit="$(git -C "$root" rev-parse --short HEAD 2>/dev/null || echo local)"
ld="-s -w -X main.version=$version -X main.commit=$commit -X main.repo=madrays/trackferry"

echo "编译 ${version}（${commit}）"
cd "$root"
mkdir -p "$here/app/server"
CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build -trimpath -ldflags "$ld" -o "$here/app/server/trackferry-amd64" ./cmd/trackferry
CGO_ENABLED=0 GOOS=linux GOARCH=arm64 go build -trimpath -ldflags "$ld" -o "$here/app/server/trackferry-arm64" ./cmd/trackferry

# manifest 里的版本号跟着 VERSION 走，免得忘改
sed -i.bak "s/^version=.*/version=$version/" "$here/manifest" && rm -f "$here/manifest.bak"

echo "打包"
fnpack="$(command -v fnpack || true)"
[ -n "$fnpack" ] || fnpack="/usr/local/bin/fnpack"
[ -x "$fnpack" ] || {
    echo "找不到 fnpack。装一个：" >&2
    echo "  curl -L https://static2.fnnas.com/fnpack/fnpack-1.3.3-darwin-arm64 -o /usr/local/bin/fnpack" >&2
    echo "  chmod +x /usr/local/bin/fnpack" >&2
    exit 1
}
cd "$here"
if [ "${1:-}" = "--sign" ]; then
    "$fnpack" build
else
    "$fnpack" build --nosign
fi
echo "产物：$here/trackferry.fpk"
