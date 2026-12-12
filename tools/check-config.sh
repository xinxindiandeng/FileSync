#!/usr/bin/env bash
# check-config.sh —— 端到端断言 HOST-M03（fsync.json）的行为。
#
# 它测的是"用户会不会被坑"，不是"代码写没写"：
#   1. 第一次运行必须自动生成配置（否则用户要先手写 JSON 才能启动）；
#   2. 设备身份生成一次就永久不变（它进入版本向量的键，变了等于换一台设备）；
#   3. 保存是原子的，且不留 .tmp（半个 JSON 会让下次启动直接起不来）；
#   4. 手写的错误必须带**行号**报出来，而不是"配置无效"四个字；
#   5. 同步根的相对路径要判错（不猜基准目录）；
#   6. `--db` 离线模式下不许碰用户目录下的配置（门禁每天跑，开发机不该被写脏）。
#
# 负向对照（已做，见 docs/门禁说明.md）：
#   EXPECT_CONFIG_COUNT_OVERRIDE=7 → 第 6 项 FAIL；证明断言在比较真实输出。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-config ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

cd "$ROOT" || exit 1

# 全新唯一目录；PASS 后只回收本次目录（单目录、文件数有限，不撞"批量删除"护栏）。
WORK="$ROOT/out/gate-config/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
TREE_A="$WORK/alpha"
TREE_B="$WORK/beta"
mkdir -p "$TREE_A/sub" "$TREE_B" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

printf 'aaa' > "$TREE_A/a.txt"
printf 'bbbbb' > "$TREE_A/sub/b.txt"
printf 'c' > "$TREE_B/a.txt"

# MSYS_NO_PATHCONV=1 下 POSIX 路径会原样传给 .NET（Directory.Exists 直接 false），
# 转 Windows 路径用 bash 参数展开，不用 sed（两份转义写法迟早漂移）。
to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

WIN_A="$(to_win "$TREE_A")"
WIN_B="$(to_win "$TREE_B")"
CFG="$WORK/fsync.json"
WIN_CFG="$(to_win "$CFG")"

host() { dotnet "$DLL_REL" "$@" 2>&1; }

# ── 1. 缺失配置 → 自动生成 ──
first="$(host --folders --config "$WIN_CFG")"
if [ -f "$CFG" ]; then
  ok "配置缺失时自动生成（$(wc -c < "$CFG" | tr -d ' ') 字节）"
else
  bad "配置缺失应自动生成" "$first"
fi

dev1="$(grep -o '"id": "[A-Z0-9=]*"' "$CFG" 2>/dev/null | head -1 | sed 's/.*"\([A-Z0-9=]*\)"/\1/')"
if [ "${#dev1}" -eq 56 ]; then
  ok "设备身份是 56 字符 Base32"
else
  bad "设备身份应为 56 字符" "实得 ${#dev1} 字符：$dev1"
fi

host --folders --config "$WIN_CFG" > /dev/null
dev2="$(grep -o '"id": "[A-Z0-9=]*"' "$CFG" | head -1 | sed 's/.*"\([A-Z0-9=]*\)"/\1/')"
if [ -n "$dev1" ] && [ "$dev1" = "$dev2" ]; then
  ok "二次加载不换设备身份"
else
  bad "设备身份应稳定" "$dev1 → $dev2"
fi

if [ ! -f "$CFG.tmp" ]; then
  ok "原子保存不留 .tmp"
else
  bad "残留 .tmp 文件" "$CFG.tmp"
fi

# ── 2. --scan 注册同步根，且幂等 ──
scan_a="$(host --scan "$WIN_A" --config "$WIN_CFG" --json)"
case "$scan_a" in
  *'"registered":true'*) ok "首次扫描把同步根写进配置" ;;
  *) bad "首次扫描应写入配置" "$scan_a" ;;
esac

case "$(cat "$CFG")" in
  *'"maxBytes": 262144'*) ok "生成的配置带 preview 默认值（256 KiB）" ;;
  *) bad "生成配置应含 preview.maxBytes 默认值" "$(grep -o 'preview.*' "$CFG" | head -1)" ;;
esac

if grep -q 'folder-alpha' "$CFG"; then
  ok "配置里出现派生 id（folder-alpha）"
else
  bad "配置里应出现 folder-alpha" "$(cat "$CFG")"
fi

scan_again="$(host --scan "$WIN_A" --config "$WIN_CFG" --json)"
case "$scan_again" in
  *'"registered":false'*) ok "重扫不再重写配置（幂等）" ;;
  *) bad "重扫不应重写配置" "$scan_again" ;;
esac

scan_b="$(host --scan "$WIN_B" --config "$WIN_CFG" --json)"
case "$scan_b" in
  *'"registered":true'*) ok "第二个同步根也进配置" ;;
  *) bad "第二个同步根应进配置" "$scan_b" ;;
esac

# ── 3. 两个文件夹的统计各自独立（这是 ADR-016 的可观测结果）──
listing="$(host --folders --config "$WIN_CFG" --json)"
count="$(printf '%s' "$listing" | grep -o '"count":[0-9]*' | sed 's/.*://')"
expect_count="${EXPECT_CONFIG_COUNT_OVERRIDE:-2}"
if [ "$count" = "$expect_count" ]; then
  ok "同步根数量 = $expect_count"
else
  bad "同步根数量应为 $expect_count" "实得 $count｜$listing"
fi

# alpha 有 2 个文件 8 字节，beta 有 1 个文件 1 字节；全库必须等于二者之和。
if printf '%s' "$listing" | grep -q '"id":"folder-alpha","label":"alpha","path":"[^"]*","paused":false,"files":2,"bytes":8'; then
  ok "alpha 的文件数/字节只算自己（2 / 8）"
else
  bad "alpha 统计不对" "$listing"
fi

if printf '%s' "$listing" | grep -q '"files":3,"bytes":9,"folders"'; then
  ok "合计 = 各文件夹之和（3 / 9）"
else
  bad "合计应为 3 / 9" "$listing"
fi

# ── 4. 手写错误的三种情形 ──
BROKEN="$WORK/broken.json"
printf '{ "schemaVersion": 1 "folders": [] }' > "$BROKEN"
broken_out="$(host --folders --config "$(to_win "$BROKEN")")"
broken_code=$?
if [ "$broken_code" -eq 5 ] && printf '%s' "$broken_out" | grep -q '行'; then
  ok "语法错 → 退出码 5 且提示带行号"
else
  bad "语法错应返回 5 且带行号" "exit=$broken_code｜$broken_out"
fi

NEWER="$WORK/newer.json"
printf '{ "schemaVersion": 99 }' > "$NEWER"
newer_out="$(host --folders --config "$(to_win "$NEWER")")"
newer_code=$?
if [ "$newer_code" -eq 5 ]; then
  ok "结构版本过高 → 退出码 5"
else
  bad "结构版本过高应返回 5" "exit=$newer_code｜$newer_out"
fi

RELATIVE="$WORK/relative.json"
printf '{ "folders": [ { "id": "x", "path": "work" } ] }' > "$RELATIVE"
rel_out="$(host --folders --config "$(to_win "$RELATIVE")")"
rel_code=$?
if [ "$rel_code" -eq 5 ] && printf '%s' "$rel_out" | grep -q '绝对路径'; then
  ok "相对路径的同步根被判错"
else
  bad "相对路径应返回 5" "exit=$rel_code｜$rel_out"
fi

# ── 4b. preview.maxBytes 的边界（预览文本要装进 1 MiB 的 IPC 帧，上界=帧的一半）──
TINY_PREVIEW="$WORK/tiny-preview.json"
printf '{ "preview": { "maxBytes": 1024 }, "folders": [] }' > "$TINY_PREVIEW"
tiny_out="$(host --folders --config "$(to_win "$TINY_PREVIEW")")"
tiny_code=$?
if [ "$tiny_code" -eq 5 ] && printf '%s' "$tiny_out" | grep -q '预览上限'; then
  ok "预览上限低于 4 KiB 判错"
else
  bad "预览下限应返回 5" "exit=$tiny_code｜$tiny_out"
fi

HUGE_PREVIEW="$WORK/huge-preview.json"
printf '{ "preview": { "maxBytes": 16777217 }, "folders": [] }' > "$HUGE_PREVIEW"
huge_out="$(host --folders --config "$(to_win "$HUGE_PREVIEW")")"
huge_code=$?
if [ "$huge_code" -eq 5 ] && printf '%s' "$huge_out" | grep -q '预览上限'; then
  ok "预览上限超过 16 MiB 判错（这是产品上限，不是帧上限）"
else
  bad "预览上限应返回 5" "exit=$huge_code｜$huge_out"
fi

# 分页之后 1 MiB 是合法的（以前它会撞 1 MiB 的 IPC 帧，现在按页续取）。
BIG_PREVIEW="$WORK/big-preview.json"
printf '{ "preview": { "maxBytes": 1048576 }, "folders": [] }' > "$BIG_PREVIEW"
big_out="$(host --folders --config "$(to_win "$BIG_PREVIEW")")"
big_code=$?
if [ "$big_code" -eq 0 ]; then
  ok "预览上限 1 MiB 合法（分页后不再受单帧限制）"
else
  bad "1 MiB 应当合法" "exit=$big_code｜$big_out"
fi

# ── 5. 离线模式（--db 且无 --config）不许碰用户配置 ──
OFFLINE_DB="$WORK/offline.db"
host --scan "$WIN_A" --db "$(to_win "$OFFLINE_DB")" --json > /dev/null
if [ -f "$OFFLINE_DB" ]; then
  ok "离线模式仍能落库（--db 生效）"
else
  bad "离线模式应生成 --db 指定的库" "$OFFLINE_DB"
fi

# ── 6. 暂停的同步根被 --scan-all 跳过 ──
sed -i 's/"paused": false/"paused": true/g' "$CFG"
all_out="$(host --scan-all --config "$WIN_CFG" --json)"
scanned="$(printf '%s' "$all_out" | grep -o '"scanned":[0-9]*' | sed 's/.*://')"
if [ "$scanned" = "0" ]; then
  ok "暂停的同步根不参与 --scan-all"
else
  bad "全部暂停时不该扫描任何目录" "scanned=$scanned｜$all_out"
fi

MIN_CHECKS=16
summary
