#!/usr/bin/env bash
# check-repair.sh —— 断言"读不到的文件"能被**看见**、能被**修好**。
#
# 背景（审计 P1-5）：这条链以前整段是空的 ——
#   * `path_cache` 没有任何写入点，于是按路径操作恒更新 0 行（静默失效）；
#   * `StaleMarker.MarkStale` 全库无调用点；`stale` 列没有读取方；
#   * `file_failure` 没有生产写入点（只有自检在写）；`FailureStore.ResolveAsync` 也没有调用点。
# 合起来的效果：一个被别的程序独占的文件，在库里和"本来就没内容"完全一样，
# 而"哪些文件同步不了"这件事，用户界面永远显示为空。
#
# 为什么必须用真句柄锁：`BlockMapBuilder` 只有在 `File.OpenHandle` 拿到
# ERROR_SHARING_VIOLATION（0x20）时才返回 `Locked`。用假 I/O 模拟只能测到我们自己的 if 分支。
# 这里用 pwsh 开一个 `FileShare.None` 的句柄（Windows 上唯一稳定的跨进程占用方式），
# 释放点由文件哨兵控制，脚本自己也不依赖 sleep 猜时序。
#
# 断言顺序即为验收口径：
#   1. 结构：扫描落库 4 个文件；锁住之后 --snapshot 报 unreadable=1；
#   2. 可见：--failures 列出 1 条、stale=1（**这条以前恒为 0**）；
#   3. 不骗人：锁着时 --repair 仍是 remaining=1、退出码 6（不能把"删掉记录"当修好）；
#   4. 修好：释放后 --repair 把 repaired=1、remaining=0、stale=0，退出码 0；
#   5. 幂等：再修一次仍是 0 条；--snapshot 不再报不可读。
#
# 负向对照（已做，见 docs/门禁说明.md 第 19 条）：把 RecordUnreadableAsync 里的
# `UPDATE entry SET stale = 1` 注释掉 → 第 4 项 FAIL（stale=0）；把 repair 的
# `remaining` 恒置 0 → 第 5 项 FAIL（退出码 0 但文件仍锁着）。
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
. "$ROOT/tools/lib.sh"

printf '== check-repair ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

# 独占句柄是这道门禁的前提。没有 pwsh 就只能退化成"什么都没测"，不能装作通过。
if ! command -v pwsh >/dev/null 2>&1; then
  bad "pwsh 可用（独占句柄的唯一来源）" "PATH 里没有 pwsh"
  MIN_CHECKS=1
  summary
fi

BASE="$ROOT/out/gate-repair"
RUN="$BASE/run-$(date +%Y%m%d-%H%M%S)-$$"
TREE="$RUN/tree"
mkdir -p "$TREE" || {
  bad "建立工作目录" "$RUN"
  MIN_CHECKS=1
  summary
}

printf 'aaa\n' > "$TREE/a.txt"
printf 'bbb\n' > "$TREE/b.txt"
printf 'ccc\n' > "$TREE/locked.txt"
printf 'ddd\n' > "$TREE/other.txt"

# POSIX → Windows 路径：bash 参数展开，不用 sed（反斜杠在 sed 里是双重转义，踩过）。
to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

WIN_TREE="$(to_win "$TREE")"
WIN_CFG="$(to_win "$RUN/cfg/fsync.json")"
WIN_DB="$(to_win "$RUN/index.db")"

run_host() { (cd "$ROOT" && dotnet "$DLL_REL" "$@"); }

field() {
  printf '%s' "$1" | sed -n "s/.*\"$2\":\(-*[0-9][0-9]*\).*/\1/p"
}

if ! run_host --scan "$WIN_TREE" --db "$WIN_DB" --config "$WIN_CFG" --json > "$RUN/scan.json" 2>&1; then
  bad "扫描测试树" "$(head -c 300 "$RUN/scan.json")"
  MIN_CHECKS=1
  summary
fi

scan_files="$(field "$(cat "$RUN/scan.json")" files)"
if [ "$scan_files" = "4" ]; then
  ok "扫描落库 4 个文件"
else
  bad "扫描落库应为 4" "实得 $scan_files"
fi

# ---- 独占 one 个文件，直到脚本写释放哨兵 ----
SENTINEL="$RUN/locked.ready"
RELEASE="$RUN/locked.release"

LOCK_PATH="$(to_win "$TREE/locked.txt")" \
LOCK_SENTINEL="$(to_win "$SENTINEL")" \
LOCK_RELEASE="$(to_win "$RELEASE")" \
pwsh -NoProfile -NonInteractive -Command '
$h = [System.IO.File]::Open($env:LOCK_PATH, "Open", "Read", "None")
New-Item -ItemType File -Force -Path $env:LOCK_SENTINEL | Out-Null
while (-not (Test-Path $env:LOCK_RELEASE)) { Start-Sleep -Milliseconds 100 }
$h.Dispose()
' > "$RUN/lock.log" 2>&1 &
LOCK_PID=$!

# 进程异常退出时别把句柄留在那儿：占着文件的"幽灵 pwsh"会让下一次门禁莫名其妙地红。
trap 'kill "$LOCK_PID" 2>/dev/null; wait "$LOCK_PID" 2>/dev/null' EXIT

held=0
i=0
while [ "$i" -lt 200 ]; do
  if [ -f "$SENTINEL" ]; then
    held=1
    break
  fi
  sleep 0.1
  i=$((i + 1))
done

if [ "$held" = "1" ]; then
  ok "已用 FileShare.None 独占 locked.txt"
else
  bad "独占句柄未建立" "$(head -c 300 "$RUN/lock.log")"
  MIN_CHECKS=8
  summary
fi

# ---- 锁着时：快照必须报不可读 ----
run_host --snapshot --db "$WIN_DB" --config "$WIN_CFG" --path "$WIN_TREE" --json \
  > "$RUN/snap-locked.json" 2> "$RUN/snap-locked.progress"
snap_locked="$(cat "$RUN/snap-locked.json")"
snap_unreadable="$(field "$snap_locked" unreadable)"
if [ "$snap_unreadable" = "1" ]; then
  ok "锁着时 --snapshot 报不可读 1 个"
else
  bad "锁着时应报 unreadable=1" "实得 $snap_unreadable｜$snap_locked"
fi

# ---- 可见：失败列表 + stale 计数（stale 以前恒为 0）----
run_host --failures --db "$WIN_DB" --config "$WIN_CFG" --json > "$RUN/failures-1.json" 2>&1
f1="$(cat "$RUN/failures-1.json")"
f1_count="$(field "$f1" count)"
f1_stale="$(field "$f1" stale)"
if [ "$f1_count" = "1" ] && [ "$f1_stale" = "1" ]; then
  ok "--failures 列出 1 条且 stale=1"
else
  bad "--failures 应为 count=1 stale=1" "count=$f1_count stale=$f1_stale｜$f1"
fi

# 记录里必须带得出路径：修的时候要知道修哪个。
if printf '%s' "$f1" | grep -q 'locked.txt'; then
  ok "--failures 输出里带得出相对路径"
else
  bad "--failures 应输出 locked.txt" "$f1"
fi

# ---- 锁着时 repair：不能假装修好 ----
run_host --repair --db "$WIN_DB" --config "$WIN_CFG" --json > "$RUN/repair-locked.json" 2>&1
repair_locked_code=$?
rl="$(cat "$RUN/repair-locked.json")"
rl_remaining="$(field "$rl" remaining)"
rl_repaired="$(field "$rl" repaired)"
if [ "$repair_locked_code" = "6" ] && [ "$rl_remaining" = "1" ] && [ "$rl_repaired" = "0" ]; then
  ok "锁着时 --repair：remaining=1、repaired=0、退出码 6"
else
  bad "锁着时 --repair 应退出 6 且 remaining=1" \
    "exit=$repair_locked_code remaining=$rl_remaining repaired=$rl_repaired｜$rl"
fi

# 失败记录不能被"修不好"这件事抹掉，否则第二次就看不见了。
run_host --failures --db "$WIN_DB" --config "$WIN_CFG" --json > "$RUN/failures-2.json" 2>&1
if [ "$(field "$(cat "$RUN/failures-2.json")" count)" = "1" ]; then
  ok "修不好时失败记录仍保留（attempts 只增不减）"
else
  bad "修不好不应删除失败记录" "$(cat "$RUN/failures-2.json")"
fi

# ---- 释放句柄，等它真的放掉 ----
: > "$RELEASE"
wait "$LOCK_PID" 2>/dev/null
trap - EXIT

released=0
i=0
while [ "$i" -lt 100 ]; do
  if (cd "$ROOT" && LOCK_PATH="$TREE/locked.txt" pwsh -NoProfile -NonInteractive -Command \
      '$h = [System.IO.File]::Open($env:LOCK_PATH, "Open", "ReadWrite", "None"); $h.Dispose(); exit 0') \
      > /dev/null 2>&1; then
    released=1
    break
  fi
  sleep 0.1
  i=$((i + 1))
done

if [ "$released" = "1" ]; then
  ok "句柄已释放（能被独占打开）"
else
  bad "句柄未释放" "20 次重试仍打不开 $TREE/locked.txt"
  MIN_CHECKS=10
  summary
fi

# ---- 释放后 repair：这次必须真修好 ----
run_host --repair --db "$WIN_DB" --config "$WIN_CFG" --json > "$RUN/repair-ok.json" 2>&1
repair_ok_code=$?
ro="$(cat "$RUN/repair-ok.json")"
ro_repaired="$(field "$ro" repaired)"
ro_remaining="$(field "$ro" remaining)"
ro_stale="$(field "$ro" stale)"
if [ "$repair_ok_code" = "0" ] && [ "$ro_repaired" = "1" ] && [ "$ro_remaining" = "0" ] && [ "$ro_stale" = "0" ]; then
  ok "释放后 --repair：repaired=1、remaining=0、stale=0、退出码 0"
else
  bad "释放后 --repair 应全部修好" \
    "exit=$repair_ok_code repaired=$ro_repaired remaining=$ro_remaining stale=$ro_stale｜$ro"
fi

run_host --failures --db "$WIN_DB" --config "$WIN_CFG" --json > "$RUN/failures-3.json" 2>&1
f3="$(cat "$RUN/failures-3.json")"
if [ "$(field "$f3" count)" = "0" ] && [ "$(field "$f3" stale)" = "0" ]; then
  ok "修好后 --failures 一条不剩且 stale=0"
else
  bad "修好后应 count=0 stale=0" "$f3"
fi

# ---- 幂等 + 快照不再报不可读 ----
run_host --repair --rel "never-existed.txt" --db "$WIN_DB" --config "$WIN_CFG" --json \
  > "$RUN/repair-idempotent.json" 2>&1
idem_code=$?
idem="$(cat "$RUN/repair-idempotent.json")"
if [ "$idem_code" = "0" ] && [ "$(field "$idem" examined)" = "0" ]; then
  ok "对没有失败记录的路径 repair 是 no-op（exit 0、examined=0）"
else
  bad "no-op repair 应 exit 0 且 examined=0" "exit=$idem_code｜$idem"
fi

run_host --snapshot --db "$WIN_DB" --config "$WIN_CFG" --path "$WIN_TREE" --json \
  > "$RUN/snap-final.json" 2> "$RUN/snap-final.progress"
snap_final="$(cat "$RUN/snap-final.json")"
if [ "$(field "$snap_final" unreadable)" = "0" ]; then
  ok "修好后 --snapshot 不再报不可读"
else
  bad "修好后 unreadable 应为 0" "$snap_final"
fi

printf '  失败项链路：锁定 → 可见 → 修不好就说修不好 → 修好 → 清零\n'
MIN_CHECKS=12
summary
