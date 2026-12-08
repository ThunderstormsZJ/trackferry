package main

import (
	"os"
	"path/filepath"
	"testing"
)

// 下载入库的「缓存盘」这一项：飞牛包靠 TRACKFERRY_CACHE_DIR 把应用设置里选的缓存目录
// 传进来（它是软链，程序自己看不出路径变了）；没设时退回 Docker 的 /cache。
func TestAcquireCachePlace(t *testing.T) {
	data := t.TempDir()
	cache := t.TempDir()

	// 没设环境变量、也没有 /cache：不列这一项。
	t.Setenv("TRACKFERRY_CACHE_DIR", "")
	if root, _, _ := acquireCachePlace(data); root != "" {
		t.Fatalf("没有缓存目录时不该列出这一项，得到 %q", root)
	}

	// 设了缓存目录：指向它下面的 downloads，标签说清是哪块盘。
	t.Setenv("TRACKFERRY_CACHE_DIR", cache)
	root, label, says := acquireCachePlace(data)
	if want := filepath.Join(cache, "downloads"); root != want {
		t.Fatalf("root = %q, want %q", root, want)
	}
	if label != "缓存目录" || says == "" {
		t.Fatalf("label/says 不对：%q / %q", label, says)
	}

	// 指向的目录不存在时当作没有（多半是没授权），不要列出个写不进去的选项。
	t.Setenv("TRACKFERRY_CACHE_DIR", filepath.Join(cache, "不存在"))
	if root, _, _ := acquireCachePlace(data); root != "" {
		t.Fatalf("目录不存在时不该列，得到 %q", root)
	}

	// 和数据目录是同一块盘时不重复列（下面已经有「数据目录」那一项了）。
	t.Setenv("TRACKFERRY_CACHE_DIR", data)
	if root, _, _ := acquireCachePlace(data); root != "" {
		t.Fatalf("和数据目录相同时不该重复列，得到 %q", root)
	}

	// 末尾多写的斜杠不该影响判断。
	t.Setenv("TRACKFERRY_CACHE_DIR", data+string(os.PathSeparator))
	if root, _, _ := acquireCachePlace(data); root != "" {
		t.Fatalf("带尾斜杠时也该认出来是同一个目录，得到 %q", root)
	}
}
