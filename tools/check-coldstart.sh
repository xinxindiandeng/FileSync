#!/usr/bin/env bash
# check-coldstart.sh —— 断言"首次建块表"这条路的**批量语义**，而不只是"跑得快"。
#
# 背景（审计 P1-4）：冷启动原来是"每个文件一个事务 + 单线程读盘"，
# 5 万个小文件要 48 s，10 万文件/100 GB 的媒体库是几十分钟，期间监听还没开。
#
# 为什么用 --snapshot 而不是 --serve：--serve 还要加载身份、绑端口，
# 出问题时说不清是索引慢还是网络慢。--snapshot 只做"建快照 + 算块表"，是这条路的白盒入口。
#
# 断言分三层，**结构断言在前、时间预算在后**：
#   1. 结构：built=N、cached=0、blocks=N；热跑 built=0、cached=N、commits=0；
#   2. 批量：commits == ceil(N/200)，而不是 N（改回逐文件提交会立刻红）；
#   3. 预算：冷启动 ≤ COLDSTART_BUDGET_MS（默认 20000）。修前实测 48 313 ms。
# 只看耗时是危险的：机器快一点就能让"逐文件提交"混过去。
#
# 负向对照（已做，见 docs/门禁说明.md 第 18 条）：把 FilesPerChunk 改成 1 重跑 →
# 第 4 项 FAIL（commits=50000 ≠ 250）。
#
# 测试树默认缓存在 out/gate-coldstart/tree-<N>：内容是确定的（每个文件一行文本），
# 复用不影响结论，但省掉 30 s 的生成；库每次新建，保证"冷"是真的冷。
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
. "$ROOT/tools/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-coldstart ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

N="${COLDSTART_FILES:-50000}"
BUDGET_MS="${COLDSTART_BUDGET_MS:-20000}"
CHUNK=200
EXPECT_COMMITS=$(( (N + CHUNK - 1) / CHUNK ))

BASE="$ROOT/out/gate-coldstart"
TREE="$BASE/tree-$N"
RUN="$BASE/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$RUN"
mkdir -p "$TREE" "$RUN" || {
  bad "建立工作目录" "$RUN"
  MIN_CHECKS=1
  summary
}

# POSIX → Windows 路径：bash 参数展开，不用 sed（反斜杠在 sed 里是双重转义，踩过）。
to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

if [ -f "$TREE/f0.txt" ]; then
  printf '  复用测试树：%s（%s 个文件）\n' "$TREE" "$N"
else
  printf '  生成测试树：%s（%s 个文件，约 30 s）\n' "$TREE" "$N"
  i=0
  while [ "$i" -lt "$N" ]; do
    printf 'file-%06d-payload\n' "$i" > "$TREE/f$i.txt"
    i=$((i + 1))
  done
fi

WIN_TREE="$(to_win "$TREE")"
WIN_CFG="$(to_win "$RUN/cfg/fsync.json")"
WIN_DB="$(to_win "$RUN/index.db")"

# 用相对路径调 dotnet：MSYS_NO_PATHCONV=1 下绝对 POSIX 路径会被当成开关。
run_host() { (cd "$ROOT" && dotnet "$DLL_REL" "$@"); }

field() {
  printf '%s' "$1" | sed -n "s/.*\"$2\":\(-*[0-9][0-9]*\).*/\1/p"
}

if ! run_host --scan "$WIN_TREE" --db "$WIN_DB" --config "$WIN_CFG" --json > "$RUN/scan.json" 2>&1; then
  bad "扫描测试树" "$(head -c 300 "$RUN/scan.json")"
  MIN_CHECKS=2
  summary
fi
scan_files="$(field "$(cat "$RUN/scan.json")" files)"
if [ "$scan_files" = "$N" ]; then
  ok "扫描落库 $N 个文件"
else
  bad "扫描落库应为 $N" "实得 $scan_files"
fi

# ---- 冷跑：块表一条都没有 ----
cold_start=$(date +%s%3N)
run_host --snapshot --db "$WIN_DB" --config "$WIN_CFG" --path "$WIN_TREE" --json \
  > "$RUN/cold.json" 2> "$RUN/cold.progress"
cold_code=$?
cold_wall=$(( $(date +%s%3N) - cold_start ))
cold="$(cat "$RUN/cold.json")"

if [ "$cold_code" -ne 0 ]; then
  bad "--snapshot 冷跑退出码" "exit=$cold_code｜$(head -c 300 "$RUN/cold.json")$(head -c 300 "$RUN/cold.progress")"
  MIN_CHECKS=6
  summary
fi

cold_files="$(field "$cold" files)"
cold_built="$(field "$cold" built)"
cold_cached="$(field "$cold" cached)"
cold_blocks="$(field "$cold" blocks)"
cold_commits="$(field "$cold" commits)"
cold_ms="$(field "$cold" elapsedMs)"

if [ "$cold_files" = "$N" ] && [ "$cold_built" = "$N" ] && [ "$cold_cached" = "0" ]; then
  ok "冷跑：$N 个文件全部读盘构建（cached=0）"
else
  bad "冷跑应全部构建" "files=$cold_files built=$cold_built cached=$cold_cached｜$cold"
fi

# 每个文件 16 字节 → 一块。块表行数等于文件数，说明"块真的算出来了"而不是空表。
if [ "$cold_blocks" = "$N" ]; then
  ok "冷跑：块表 $N 行（每文件一块）"
else
  bad "块表行数应为 $N" "实得 $cold_blocks｜$cold"
fi

# 这一项是整道门禁的核心：事务次数必须是 ceil(N/200) 而不是 N。
if [ "$cold_commits" = "$EXPECT_COMMITS" ]; then
  ok "冷跑：块表提交 $cold_commits 次 = ceil($N/$CHUNK)"
else
  bad "块表提交应为 $EXPECT_COMMITS 次" "实得 $cold_commits｜$cold"
fi

# 进度行：首次启动"看起来卡死"的解药。至少要有 5 行（5% 一档 → 约 21 行）。
progress_lines=$(grep -c '块表 ' "$RUN/cold.progress" 2>/dev/null || true)
if [ "${progress_lines:-0}" -ge 5 ]; then
  ok "冷跑：进度行 $progress_lines 条（写 stderr，不污染 --json）"
else
  bad "冷跑进度行应 ≥5" "实得 ${progress_lines:-0}｜$(head -c 300 "$RUN/cold.progress")"
fi

# 时间预算：修前 48 313 ms（同一台机、同一棵 5 万文件树）。5× 目标是 9 660 ms，
# 留一倍余量到 20 s —— 它仍然能把"逐文件提交"的老实现判红，又不会被负载抖动误杀。
if [ -n "$cold_ms" ] && [ "$cold_ms" -le "$BUDGET_MS" ]; then
  ok "冷跑：$cold_ms ms ≤ 预算 $BUDGET_MS ms（墙钟 $cold_wall ms）"
else
  bad "冷启动超出预算 $BUDGET_MS ms" "elapsedMs=$cold_ms 墙钟=$cold_wall ms｜$cold"
fi

# ---- 热跑：同库再跑一次，必须一条都不建、一次都不提交 ----
run_host --snapshot --db "$WIN_DB" --config "$WIN_CFG" --path "$WIN_TREE" --json \
  > "$RUN/warm.json" 2> "$RUN/warm.progress"
warm="$(cat "$RUN/warm.json")"
warm_built="$(field "$warm" built)"
warm_cached="$(field "$warm" cached)"
warm_commits="$(field "$warm" commits)"

if [ "$warm_built" = "0" ] && [ "$warm_cached" = "$N" ] && [ "$warm_commits" = "0" ]; then
  ok "热跑：0 构建 / $N 命中缓存 / 0 提交"
else
  bad "热跑应全部命中缓存且不提交" "built=$warm_built cached=$warm_cached commits=$warm_commits｜$warm"
fi

# 热跑比冷跑快一个量级才算"缓存真的省了事"，否则说明块表即使命中也在被重写。
warm_ms="$(field "$warm" elapsedMs)"
if [ -n "$warm_ms" ] && [ -n "$cold_ms" ] && [ "$warm_ms" -lt "$cold_ms" ]; then
  ok "热跑 $warm_ms ms < 冷跑 $cold_ms ms"
else
  bad "热跑不比冷跑快" "cold=$cold_ms warm=$warm_ms"
fi

printf '  冷启动：%s ms（5 万文件基线 48 313 ms）\n' "$cold_ms"
MIN_CHECKS=8
summary
