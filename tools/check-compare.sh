#!/usr/bin/env bash
# check-compare.sh —— 分段对比（服务端算差异）的端到端门禁。
#
# 验的不是"diff 函数返回了几块"，而是只能量、算不出来的性质：
#   1. 3 万行日志改 3 处 → 正好 3 处改动，且**改动处数与 GNU diff 独立数出来的一致**（双实现对照）；
#   2. 每个块的文本逐行等于源文件对应行（行号整体错位、块错切都在这里失败）；
#   3. 逐页翻完 sent == totalHunks（分页不漏块、next 单调前进）；
#   4. 每一页序列化后 < 1 MiB —— 预算算得对不对，只有真序列化一次才知道；
#   5. 单块超预算时按行截断(clipped)但仍返回一块（否则 next 不前进，界面卡死）。
#
# 为什么用 --diff-probe 而不是起 daemon 走管道：探针驱动的是 BlockDiff + DiffPager
# 本身（生产代码路径），而"块的每一行是否等于源文件"必须看到两侧全文才判得出来。
# 管道那一层由 IpcServer 的写侧帧守卫覆盖，两条合起来才是完整证据链。
#
# 负向对照（docs/门禁说明.md 第 50 条）：
#   把 DiffPager.Page 的 `if (hunks.Count > 0) break;` 改成无条件 `break`，
#   第 9 项（clipped）立刻红 —— 单块超预算时一页都发不出来，sent 停在 0。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-compare ==\n'

MIN_CHECKS=11

# run-all 会导 MSYS_NO_PATHCONV=1：POSIX 绝对路径不再自动转 Windows 路径，统一用 to_win。
to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

cd "$ROOT" || exit 1

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "缺少 daemon 产物" "$DLL_REL（先 dotnet build）"
  summary
fi

WORK="$ROOT/out/compare"
mkdir -p "$WORK" 2>/dev/null || true

# 每次跑用全新子目录，不删旧文件（沙箱对批量删除有护栏，且旧文件留着无害）。
RUN="$WORK/run-$(date +%Y%m%d-%H%M%S)-$$"
mkdir -p "$RUN" || exit 1

json_num() { printf '%s' "$1" | grep -o "\"$2\":[0-9]*" | cut -d: -f2; }

probe() {
  local old="$1" new="$2" budget="$3"
  dotnet "$DLL_REL" --diff-probe "$(to_win "$old")" --new "$(to_win "$new")" \
    --max-bytes "$budget" --json 2>&1
}

# ── 夹具 1：3 万行日志，改 3 处（首处 WARN / 中间追加 / 末处 ERROR）──
OLD="$RUN/old.log"
NEW="$RUN/new.log"
awk 'BEGIN { for (i = 0; i < 30000; i++) printf "2026-11-27T10:%02d:%02d INFO  sync progress %d / 30000\n", int(i/60)%60, i%60, i }' > "$OLD"
awk 'BEGIN {
  for (i = 0; i < 30000; i++) {
    if (i == 100) print "2026-11-27T10:01:40 WARN  retry once";
    else if (i == 15000) print "2026-11-27T10:00:00 INFO  sync progress 15000 / 30000 (verified)";
    else if (i == 29000) print "2026-11-27T18:03:20 ERROR transfer aborted";
    else printf "2026-11-27T10:%02d:%02d INFO  sync progress %d / 30000\n", int(i/60)%60, i%60, i;
  }
}' > "$NEW"

base_json="$(probe "$OLD" "$NEW" 262144)"
base_code=$?

if [ "$base_code" -eq 0 ] && printf '%s' "$base_json" | grep -q '"ok":true'; then
  ok "3 万行改 3 处：探针自校验通过（块文本逐行等于源文件）"
else
  bad "3 万行改 3 处的自校验应通过" "exit=$base_code｜$base_json"
fi

hunks="$(json_num "$base_json" totalHunks)"
if [ "${hunks:-0}" -eq 3 ]; then
  ok "改动处数 = 3"
else
  bad "改动处数应为 3" "实得 ${hunks:-?}｜$base_json"
fi

changed="$(json_num "$base_json" changedLines)"
if [ "${changed:-0}" -eq 6 ]; then
  ok "改动行数 = 6（3 处各删 1 增 1）"
else
  bad "改动行数应为 6" "实得 ${changed:-?}｜$base_json"
fi

# 双实现对照：GNU diff 独立数 @@ 块，不引实现里的任何算式。
diff_hunks="$(diff -U0 "$OLD" "$NEW" 2>/dev/null | grep -c '^@@')"
if [ "${diff_hunks:-0}" -eq "${hunks:-0}" ]; then
  ok "改动处数与 GNU diff 独立统计一致（${diff_hunks} 处）"
else
  bad "改动处数应与 diff -U0 的 @@ 数一致" "diff=${diff_hunks:-?} 探针=${hunks:-?}"
fi

sent="$(json_num "$base_json" sent)"
if [ "${sent:-0}" -eq "${hunks:-0}" ] && [ "$(json_num "$base_json" pages)" -eq 1 ]; then
  ok "一页发完且不漏块（sent=${sent}）"
else
  bad "sent 应等于 totalHunks 且只有 1 页" "$base_json"
fi

maxframe="$(json_num "$base_json" maxFrame)"
if [ "${maxframe:-0}" -gt 0 ] && [ "${maxframe:-0}" -lt 1048576 ]; then
  ok "响应帧远小于上限（${maxframe} B）"
else
  bad "响应帧应 > 0 且 < 1 MiB" "实得 ${maxframe:-?} B"
fi

# ── 夹具 2：两侧完全相同 → 0 处改动 ──
same_json="$(probe "$OLD" "$OLD" 262144)"
if printf '%s' "$same_json" | grep -q '"ok":true' && [ "$(json_num "$same_json" totalHunks)" -eq 0 ]; then
  ok "两侧完全相同 → 0 处改动"
else
  bad "相同文件应报 0 处改动" "$same_json"
fi

# ── 夹具 3：中段插入 40 行 → 1 处改动、只增不删 ──
INS="$RUN/inserted.log"
awk -v ins=1000 'NR == ins {
  for (i = 0; i < 40; i++) printf "2026-11-27T11:00:%02d DEBUG 新增段 %d\n", i, i
} { print }' "$OLD" > "$INS"

ins_json="$(probe "$OLD" "$INS" 262144)"
if printf '%s' "$ins_json" | grep -q '"ok":true' \
   && [ "$(json_num "$ins_json" totalHunks)" -eq 1 ] \
   && [ "$(json_num "$ins_json" changedLines)" -eq 40 ]; then
  ok "中段插入 40 行 → 1 处改动、40 行（纯新增）"
else
  bad "插入 40 行应报 1 处改动 / 40 行" "$ins_json"
fi

# ── 夹具 4：单块超预算 → 必须截断后仍给一块（否则 next 不前进）──
WIDE_OLD="$RUN/wide-old.log"
WIDE_NEW="$RUN/wide-new.log"
printf 'header\n' > "$WIDE_OLD"
awk 'BEGIN { print "header"; for (i = 0; i < 5000; i++) printf "新增行 %05d abcdefghijklmnopqrstuvwxyz\n", i }' > "$WIDE_NEW"

clip_json="$(probe "$WIDE_OLD" "$WIDE_NEW" 4096)"
clip_code=$?
if [ "$clip_code" -eq 0 ] \
   && [ "$(json_num "$clip_json" totalHunks)" -eq 1 ] \
   && [ "$(json_num "$clip_json" sent)" -eq 1 ] \
   && [ "$(json_num "$clip_json" clipped)" -eq 1 ]; then
  ok "单块超预算 → 截断但仍返回（clipped=1，next 前进）"
else
  bad "超预算的单块应被截断后返回" "exit=$clip_code｜$clip_json"
fi

# ── 夹具 5：200 处改动 + 小预算 → 必须翻多页，且总共不漏 ──
MANY_OLD="$RUN/many-old.log"
MANY_NEW="$RUN/many-new.log"
awk 'BEGIN { for (i = 0; i < 20000; i++) print "line " i }' > "$MANY_OLD"
awk 'BEGIN { for (i = 0; i < 20000; i++) { if (i % 100 == 50) print "changed " i; else print "line " i } }' > "$MANY_NEW"

many_json="$(probe "$MANY_OLD" "$MANY_NEW" 2048)"
many_pages="$(json_num "$many_json" pages)"
if printf '%s' "$many_json" | grep -q '"ok":true' \
   && [ "$(json_num "$many_json" totalHunks)" -eq 200 ] \
   && [ "$(json_num "$many_json" sent)" -eq 200 ] \
   && [ "${many_pages:-0}" -gt 1 ]; then
  ok "200 处改动 + 2 KiB 预算 → ${many_pages} 页发完不漏块"
else
  bad "200 处改动应翻多页且 sent=200" "pages=${many_pages:-?}｜$many_json"
fi

# ── 负向对照：不存在的文件必须失败（探针会红，不是永远绿）──
missing_out="$(dotnet "$DLL_REL" --diff-probe "$(to_win "$RUN/no-such")" --new "$(to_win "$NEW")" --json 2>&1)"
missing_code=$?
if [ "$missing_code" -eq 2 ]; then
  ok "探针自身会红：不存在的文件返回 2"
else
  bad "不存在的文件应返回 2" "exit=$missing_code｜$missing_out"
fi

summary
