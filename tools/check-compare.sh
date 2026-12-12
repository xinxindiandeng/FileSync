#!/usr/bin/env bash
# check-compare.sh —— 分段对比（服务端算差异）的端到端门禁。
#
# 验的不是"diff 函数返回了几块"，而是只能量、算不出来的性质：
#   1. 3 万行日志改 3 处 → 正好 3 处改动，且**改动处数与 GNU diff 独立数出来的一致**（双实现对照）；
#   2. 每个块的文本逐行等于源文件对应行（行号整体错位、块错切都在这里失败）；
#   3. 逐页翻完 sent == totalHunks（分页不漏块、next 单调前进）；
#   4. 每一页序列化后 < 1 MiB —— 预算算得对不对，只有真序列化一次才知道；
#   5. 极大的单块按**预算**切成多段，段段自己装得下（clipped=0，内容完整）——
#      段大小不是写死的常数，换预算段数就变（3 / 9 / 132）。
#
# 为什么用 --diff-probe 而不是起 daemon 走管道：探针驱动的是 BlockDiff + DiffPager
# 本身（生产代码路径），而"块的每一行是否等于源文件"必须看到两侧全文才判得出来。
# 管道那一层由 IpcServer 的写侧帧守卫覆盖，两条合起来才是完整证据链。
#
# 负向对照（docs/门禁说明.md 第 50 条）：
#   ① 把 DiffPager.Page 的 `if (hunks.Count > 0) break;` 改成无条件 `break`，
#      「超预算的片段应被截断返回」立刻红 —— 一页都发不出来，sent 停在 0；
#   ② 把 DiffPager.Segments 的 pieces 恒设为 1（等于不切），
#      「5000 行单块 + 4 KiB → 多段且 clipped=0」立刻红（会退回"1 段 + 截断"）。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-compare ==\n'

MIN_CHECKS=15

# 20 万行上界的时间预算。上界处的实测值随机器方差大（见 docs 关于墙钟的告诫），
# 所以默认给到 20 s：只有"退化到 O(n²)/重复重算整份文件"这种量级才会撞线。
DIFF200K_BUDGET_MS="${DIFF200K_BUDGET_MS:-20000}"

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

# 每次跑用全新子目录；FAIL 保留现场，PASS 后由 lib.sh 回收本次目录（文件数很少，不触发批量删除护栏）。
RUN="$WORK/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$RUN"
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

# ── 夹具 4：极大的单块 → 按预算切成多段，每段自己装得下（不是"截断后丢内容"）──
# 5000 行纯新增是一整块（没有唯一行可锚），正是"整段重写"的形状。
WIDE_OLD="$RUN/wide-old.log"
WIDE_NEW="$RUN/wide-new.log"
printf 'header\n' > "$WIDE_OLD"
awk 'BEGIN { print "header"; for (i = 0; i < 5000; i++) printf "新增行 %05d abcdefghijklmnopqrstuvwxyz\n", i }' > "$WIDE_NEW"

clip_json="$(probe "$WIDE_OLD" "$WIDE_NEW" 4096)"
clip_code=$?
clip_hunks="$(json_num "$clip_json" totalHunks)"
if [ "$clip_code" -eq 0 ] \
   && printf '%s' "$clip_json" | grep -q '"ok":true' \
   && [ "${clip_hunks:-0}" -gt 1 ] \
   && [ "$(json_num "$clip_json" clipped)" -eq 0 ]; then
  ok "5000 行单块 + 4 KiB 预算 → 切成 ${clip_hunks} 段，段段装得下（clipped=0）"
else
  bad "大块应按预算切段且不截断" "exit=$clip_code｜$clip_json"
fi

# ── 夹具 4b：段大小由预算推出来，不是写死的常数 ──
# 写死 2000 行的话，三档预算会得到同一个段数；按预算推则是"预算越小段越多"。
h256="$(json_num "$(probe "$WIDE_OLD" "$WIDE_NEW" 262144)" totalHunks)"
h64="$(json_num "$(probe "$WIDE_OLD" "$WIDE_NEW" 65536)" totalHunks)"
h4="$(json_num "$(probe "$WIDE_OLD" "$WIDE_NEW" 4096)" totalHunks)"
c256="$(json_num "$(probe "$WIDE_OLD" "$WIDE_NEW" 262144)" clipped)"
c64="$(json_num "$(probe "$WIDE_OLD" "$WIDE_NEW" 65536)" clipped)"
if [ "${h256:-0}" -ge 2 ] && [ "${h256:-0}" -lt "${h64:-0}" ] && [ "${h64:-0}" -lt "${h4:-0}" ] \
   && [ "${c256:-1}" -eq 0 ] && [ "${c64:-1}" -eq 0 ]; then
  ok "段数随预算变小而变多且都不截断（256K→${h256} 段 / 64K→${h64} 段 / 4K→${h4} 段）"
else
  bad "段大小应由预算推导（预算越小段越多）" "h256=${h256:-?} h64=${h64:-?} h4=${h4:-?} c256=${c256:-?} c64=${c64:-?}"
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

# ── 夹具 6：20 万行上界（DiffLimit.MaxLines）实测耗时 / 内存 ──
# 文档记下的两个"没测过"都在这儿变成可复跑的事实：
#   ① 20 万行 + 改 200 处的真实耗时（零状态 = 每次翻页重算，用户等的就是这笔钱）；
#   ② 上界处的内存（行数组 + DP 表），用进程峰值与分配量两个口径量。
# 只判"没退化"的粗阈值 + 打印实测值；具体数字用于判断要不要做缓存，不做红绿卡口。
BIG_OLD="$RUN/big-old.log"
BIG_NEW="$RUN/big-new.log"
awk 'BEGIN { for (i = 0; i < 200000; i++) printf "2026-11-28T09:%02d:%02d INFO  record %06d payload abcdefghij\n", int(i/60)%60, i%60, i }' > "$BIG_OLD"
awk 'BEGIN {
  for (i = 0; i < 200000; i++) {
    if (i % 1000 == 500) printf "2026-11-28T09:%02d:%02d WARN  record %06d payload abcdefghij (changed)\n", int(i/60)%60, i%60, i;
    else printf "2026-11-28T09:%02d:%02d INFO  record %06d payload abcdefghij\n", int(i/60)%60, i%60, i;
  }
}' > "$BIG_NEW"

big_json="$(probe "$BIG_OLD" "$BIG_NEW" 262144)"
big_hunks="$(json_num "$big_json" totalHunks)"
big_ms="$(json_num "$big_json" elapsedMs)"
big_diff_ms="$(json_num "$big_json" diffMs)"
big_alloc="$(json_num "$big_json" allocMB)"
big_peak="$(json_num "$big_json" peakMB)"
if printf '%s' "$big_json" | grep -q '"ok":true' && [ "${big_hunks:-0}" -eq 200 ]; then
  ok "20 万行改 200 处：自校验通过（${big_hunks} 段；耗时 ${big_ms:-?} ms，diff ${big_diff_ms:-?} ms，分配 ${big_alloc:-?} MB，峰值 ${big_peak:-?} MB）"
else
  bad "20 万行改 200 处应自校验通过且 200 段" "$big_json"
fi

if [ "${big_ms:-0}" -gt 0 ] && [ "${big_ms:-0}" -le "$DIFF200K_BUDGET_MS" ]; then
  ok "20 万行耗时 ${big_ms} ms ≤ 预算 ${DIFF200K_BUDGET_MS} ms（diff ${big_diff_ms:-?} ms）"
else
  bad "20 万行耗时超出预算 ${DIFF200K_BUDGET_MS} ms" "elapsedMs=${big_ms:-?}｜$big_json"
fi

# 内存上界只挡"数量级退化"（例如按 10 倍重复读入 / O(n²) 辅助表），不锁具体 MB。
if [ "${big_alloc:-0}" -gt 0 ] && [ "${big_alloc:-0}" -le 1024 ] && [ "${big_peak:-0}" -le 1024 ]; then
  ok "20 万行内存有界（分配 ${big_alloc} MB / 峰值 ${big_peak} MB ≤ 1 GiB）"
else
  bad "20 万行内存超出 1 GiB" "alloc=${big_alloc:-?} MB peak=${big_peak:-?} MB"
fi

# ── 夹具 7：超过上界必须如实拒绝（200,001 行 → exit 2），不是静默截断 ──
OVER="$RUN/over-limit.log"
awk 'BEGIN { for (i = 0; i < 200001; i++) print "line " i }' > "$OVER"
over_out="$(dotnet "$DLL_REL" --diff-probe "$(to_win "$OVER")" --new "$(to_win "$OVER")" --json 2>&1)"
over_code=$?
if [ "$over_code" -eq 2 ] && printf '%s' "$over_out" | grep -q '行数超过上限'; then
  ok "200,001 行 → 如实拒绝（exit 2，行数超过上限）"
else
  bad "超上界应返回 2 并说明行数超限" "exit=$over_code｜$over_out"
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
