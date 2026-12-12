#!/usr/bin/env bash
# check-io.sh —— 断言"别的程序正打开着的文件"能被同步（审计 P2-17 / P2-18）。
#
# 背景：`BlockMapBuilder` 以前用 `FileShare.Read` 打开文件。若另一个进程以**写**方式
# 打开（日志、正在下载的文件），`File.OpenHandle` 立刻拿到 ERROR_SHARING_VIOLATION，
# 于是返回 `BlockMap.Locked` —— 那个文件**永远不会**进索引，也永远不会被传出去。
# 这不是"偶发失败"，是一条静默的永久遗漏。
#
# 判据分四层，缺一层就说明只改了表面：
#   1. 可见：被写句柄持有的文件，`--snapshot` 应报**可读**（unreadable 只数真独占的那个）；
#   2. 真传：`--serve` + `--pull` 把那个文件逐字节搬过去（cmp 自己读盘，不信程序自报）；
#   3. 不越界：`FileShare.None`（真独占）仍然判 `unreadable`，且进失败表 —— 放开共享
#      不等于取消"独占"这个概念；
#   4. 跟得上：释放句柄并追加内容后重扫，`--snapshot` 的字节数跟着涨（缓存不会把旧长度当事实）。
#
# 为什么必须用真句柄：假 I/O 只能测到我们自己的 if 分支，测不到 Windows 的共享检查。
# 负向对照（docs/门禁说明.md 第 21 条）：把共享模式改回 `FileShare.Read`，
# 第 5 项立刻红（unreadable 从 1 变 2）。
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
. "$ROOT/tools/lib.sh"

printf '== check-io ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

if ! command -v pwsh >/dev/null 2>&1; then
  bad "pwsh 可用（跨进程句柄的唯一来源）" "PATH 里没有 pwsh"
  MIN_CHECKS=1
  summary
fi

WORK="$ROOT/out/gate-io/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
A="$WORK/tree-a"
B="$WORK/tree-b"
DST="$WORK/dst"
mkdir -p "$A" "$B" "$DST" "$WORK/da" "$WORK/db" "$WORK/rx" || {
  bad "建立工作目录" "$WORK"
  MIN_CHECKS=1
  summary
}

printf 'held-and-syncable\n' > "$A/held.log"
printf 'plain\n' > "$A/plain.txt"
printf 'second-tree\n' > "$B/held2.log"
printf 'exclusive\n' > "$B/locked.bin"

to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

host() { (cd "$ROOT" && dotnet "$DLL_REL" "$@"); }

field() {
  printf '%s' "$1" | sed -n "s/.*\"$2\":\(-*[0-9][0-9]*\).*/\1/p"
}

WIN_A="$(to_win "$A")"
WIN_B="$(to_win "$B")"
DB_A="$(to_win "$WORK/da/index.db")"
CFG_A="$(to_win "$WORK/da/fsync.json")"
DB_B="$(to_win "$WORK/db/index.db")"
CFG_B="$(to_win "$WORK/db/fsync.json")"
WIN_DST="$(to_win "$DST")"

# 接收侧必须用**自己的**库：拿被拉方的库去拉取，索引里"已经全都有了"，计划会是空的
# （第一次跑就是这么错的：pull 报 failed:0 / files:0，落盘目录空，看着像成功）。
DB_R="$(to_win "$WORK/rx/index.db")"
CFG_R="$(to_win "$WORK/rx/fsync.json")"

# ---- 持有写句柄（写访问 + ReadWrite 共享 = 日志/下载机的形态）----
REL_A="$WORK/a.release"
REL_B="$WORK/b.release"
SENT_A="$WORK/a.ready"
SENT_B="$WORK/b.ready"

HELD_1="$(to_win "$A/held.log")" HELD_2="$(to_win "$B/held2.log")" \
HELD_SENTINEL="$(to_win "$SENT_A")" HELD_RELEASE="$(to_win "$REL_A")" \
pwsh -NoProfile -NonInteractive -Command '
$h1 = [System.IO.File]::Open($env:HELD_1, "Open", "ReadWrite", "ReadWrite")
$h2 = [System.IO.File]::Open($env:HELD_2, "Open", "ReadWrite", "ReadWrite")
New-Item -ItemType File -Force -Path $env:HELD_SENTINEL | Out-Null
while (-not (Test-Path $env:HELD_RELEASE)) { Start-Sleep -Milliseconds 100 }
$h1.Dispose(); $h2.Dispose()
' > "$WORK/hold-a.log" 2>&1 &
HOLD_A_PID=$!
trap 'kill "$HOLD_A_PID" "${HOLD_B_PID:-0}" 2>/dev/null; wait 2>/dev/null' EXIT

held=0
for _ in $(seq 1 200); do
  if [ -f "$SENT_A" ]; then
    held=1
    break
  fi
  sleep 0.1
done
if [ "$held" = "1" ]; then
  ok "两个文件已被写句柄持有（FileAccess.Write + FileShare.ReadWrite）"
else
  bad "写句柄未建立" "$(head -c 300 "$WORK/hold-a.log")"
  MIN_CHECKS=3
  summary
fi

# ---- 1. 落库（扫描发生在独占之前，否则条目根本不会建出来）----
scan_a="$(host --scan "$WIN_A" --db "$DB_A" --config "$CFG_A" --folder tree --json 2>&1)"
if [ "$(field "$scan_a" files)" = "2" ]; then
  ok "tree-a 落库 2 个文件"
else
  bad "tree-a 应落 2 个文件" "$scan_a"
fi

scan_b="$(host --scan "$WIN_B" --db "$DB_B" --config "$CFG_B" --json 2>&1)"
if [ "$(field "$scan_b" files)" = "2" ]; then
  ok "tree-b 落库 2 个文件"
else
  bad "tree-b 应落 2 个文件" "$scan_b"
fi

# ---- 2. 真独占（FileShare.None）——这条必须仍然判"不可读" ----
LOCKED="$(to_win "$B/locked.bin")" LOCKED_SENTINEL="$(to_win "$SENT_B")" LOCKED_RELEASE="$(to_win "$REL_B")" \
pwsh -NoProfile -NonInteractive -Command '
$h = [System.IO.File]::Open($env:LOCKED, "Open", "ReadWrite", "None")
New-Item -ItemType File -Force -Path $env:LOCKED_SENTINEL | Out-Null
while (-not (Test-Path $env:LOCKED_RELEASE)) { Start-Sleep -Milliseconds 100 }
$h.Dispose()
' > "$WORK/hold-b.log" 2>&1 &
HOLD_B_PID=$!

exclusive=0
for _ in $(seq 1 200); do
  if [ -f "$SENT_B" ]; then
    exclusive=1
    break
  fi
  sleep 0.1
done
if [ "$exclusive" = "1" ]; then
  ok "locked.bin 已被 FileShare.None 独占"
else
  bad "独占句柄未建立" "$(head -c 300 "$WORK/hold-b.log")"
  MIN_CHECKS=4
  summary
fi

# ---- 3. 可见性：写共享的那个可读，真独占的那个不可读 ----
snap_b="$(host --snapshot --db "$DB_B" --config "$CFG_B" --path "$WIN_B" --json 2> "$WORK/snap-b.progress")"
unreadable="$(field "$snap_b" unreadable)"
if [ "$unreadable" = "1" ]; then
  ok "写共享文件可建块表、真独占仍判不可读（unreadable=1）"
else
  bad "unreadable 应为 1（修前是两个都不可读 = 2）" "实得 $unreadable｜$snap_b"
fi

blocks_b="$(field "$snap_b" blocks)"
if [ -n "$blocks_b" ] && [ "$blocks_b" -ge 1 ]; then
  ok "被写句柄持有的文件切出了块（blocks=$blocks_b）"
else
  bad "被写句柄持有的文件应至少 1 块" "$snap_b"
fi

unstable="$(field "$snap_b" unstable)"
if [ "$unstable" = "0" ]; then
  ok "没有文件被误判为\"读取期间在变\"（unstable=0）"
else
  bad "unstable 应为 0（没有人正在写）" "实得 $unstable｜$snap_b"
fi

failures="$(host --failures --db "$DB_B" --config "$CFG_B" --json 2>&1)"
if [ "$(field "$failures" count)" = "1" ]; then
  ok "失败表里只有真独占的那一个"
else
  bad "失败表应只记 1 条" "$failures"
fi

# ---- 4. 真传：被写句柄持有的文件必须逐字节到达对端 ----
dotnet "$DLL_REL" --serve --folder tree --db "$DB_A" --config "$CFG_A" --port 0 \
  --id-file "$(to_win "$WORK/da/peer.id")" --once --allow-unpaired > "$WORK/serve.log" 2>&1 &
SERVE_PID=$!

ready=0
for _ in $(seq 1 200); do
  if [ -s "$WORK/da/peer.id" ] && grep -q 'endpoint:' "$WORK/serve.log"; then
    ready=1
    break
  fi
  sleep 0.1
done
if [ "$ready" = "1" ]; then
  ok "--serve 起来并打印 endpoint"
else
  bad "--serve 未能就绪" "$(tail -3 "$WORK/serve.log" 2>/dev/null | tr '\n' ' ')"
  MIN_CHECKS=8
  summary
fi

PEER_ID="$(cat "$WORK/da/peer.id")"
PORT="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$WORK/serve.log" | head -1)"

pull="$(host --pull 127.0.0.1 --port "$PORT" --peer-id "$PEER_ID" \
  --into "$WIN_DST" --db "$DB_R" --config "$CFG_R" --folder tree --json 2>&1)"
wait "$SERVE_PID" 2>/dev/null

case "$pull" in
  *'"failed":0'*) ok "拉取无失败项" ;;
  *) bad "拉取应有 failed:0" "$pull" ;;
esac

if cmp -s "$A/held.log" "$DST/held.log" && cmp -s "$A/plain.txt" "$DST/plain.txt"; then
  ok "被写句柄持有的文件也逐字节到达"
else
  bad "落盘内容与源不一致" "$(ls -l "$DST" 2>/dev/null | tr '\n' ' ')"
fi

# ---- 5. 跟得上：释放 + 追加 → 重扫后字节数与块表都跟着走 ----
: > "$REL_A"
: > "$REL_B"
wait "$HOLD_A_PID" 2>/dev/null
wait "$HOLD_B_PID" 2>/dev/null
trap - EXIT

bytes_before="$(field "$snap_b" bytes)"
printf 'extra\n' >> "$B/held2.log"

host --scan "$WIN_B" --db "$DB_B" --config "$CFG_B" --json > "$WORK/scan-b2.json" 2>&1
snap_b2="$(host --snapshot --db "$DB_B" --config "$CFG_B" --path "$WIN_B" --json 2>/dev/null)"
bytes_after="$(field "$snap_b2" bytes)"
delta=$(( ${bytes_after:-0} - ${bytes_before:-0} ))
if [ "$delta" = "6" ]; then
  ok "追加 6 字节后快照字节数跟着涨（不把旧长度当事实）"
else
  bad "追加后字节数应 +6" "before=$bytes_before after=$bytes_after delta=$delta｜$snap_b2"
fi

if [ "$(field "$snap_b2" unreadable)" = "0" ]; then
  ok "释放句柄后不再有不可读项"
else
  bad "释放后 unreadable 应为 0" "$snap_b2"
fi

MIN_CHECKS=13
summary
