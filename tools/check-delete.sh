#!/usr/bin/env bash
# check-delete.sh —— 端到端断言"删除会传播，但不会失控"（ENGN-M06 + 墓碑 + 版本库）。
#
# 它测的是**行为**，不是"代码写没写"：
#   1. 本地确认删除（--delete）写的墓碑，能通过索引推到对端；
#   2. 对端真的把文件删掉，且**内容先在版本库里留了一份**（删了可恢复）；
#   3. 第二次拉取不再重复删（幂等：墓碑不会反复触发）；
#   4. 一次性删太多时被 G5 阈值拦住：**文件仍在**（这就是保护的全部意义）；
#   5. --allow-deletes 是"用户确认这一批"，不是常驻开关；
#   6. 目录删除按"子项先删、目录删空后才删"生效（非空目录不动）；
#   7. 版本库目录不会被扫描器当成业务内容（否则备份会被同步出去）。
#
# 负向对照（见 docs/门禁说明.md 第 12 条）：
#   EXPECT_DELETED_COUNT_OVERRIDE=0 → 第 7 项 FAIL（其余仍 PASS）。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-delete ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

cd "$ROOT" || exit 1

WORK="$ROOT/out/gate-delete/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
SRC="$WORK/src"
DST="$WORK/b/dst"
mkdir -p "$SRC/sub" "$WORK/a" "$WORK/b" "$DST" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

printf 'aaa' > "$SRC/a.txt"
printf 'bbb' > "$SRC/b.txt"
printf 'ccc' > "$SRC/c.txt"
printf 'ddd' > "$SRC/d.txt"
printf 'eee' > "$SRC/e.txt"
echo 'fff' > "$SRC/f.txt"
head -c 2097152 /dev/urandom > "$SRC/sub/big.bin"

to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

host() { dotnet "$DLL_REL" "$@"; }

WIN_SRC="$(to_win "$SRC")"
WIN_DST="$(to_win "$DST")"
DB_A="$(to_win "$WORK/a/index.db")"
DB_B="$(to_win "$WORK/b/index.db")"
CFG_A="$(to_win "$WORK/a/fsync.json")"
CFG_B="$(to_win "$WORK/b/fsync.json")"

# ── 0. 源目录落库 ──
scan="$(host --scan "$WIN_SRC" --db "$DB_A" --config "$CFG_A" --folder tree --json 2>&1)"
case "$scan" in
  *'"files":7'*) ok "源目录落库（7 个文件 / 1 个子目录）" ;;
  *) bad "源目录应落 7 个文件" "$scan" ;;
esac

start_serve() {
  local log="$1" idfile="$2"
  # 直接后台化 dotnet：经 shell 函数后台化时 $! 是子 shell，kill/wait 都打不到 daemon。
  dotnet "$DLL_REL" --serve --folder tree --db "$DB_A" --config "$CFG_A" --port 0 \
    --id-file "$(to_win "$idfile")" --once --allow-unpaired > "$log" 2>&1 &
  SERVE_PID=$!

  for _ in $(seq 1 200); do
    if [ -s "$idfile" ] && grep -q 'endpoint:' "$log"; then
      return 0
    fi
    sleep 0.1
  done
  return 1
}

# pull <日志文件> [额外参数...]：起一对 serve/pull，返回 pull 的 JSON 到 stdout
pull_once() {
  local log="$1"
  local idfile="$WORK/a/$(basename "$log" .log).id"
  shift

  if ! start_serve "$log" "$idfile"; then
    printf '{"error":"serve-not-ready"}'
    return 1
  fi

  local peer port
  peer="$(cat "$idfile")"
  port="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$log" | head -1)"

  host --pull 127.0.0.1 --port "$port" --peer-id "$peer" \
    --into "$WIN_DST" --db "$DB_B" --config "$CFG_B" --folder tree --json "$@" 2>&1
  local code=$?
  wait $SERVE_PID 2>/dev/null
  return $code
}

num() {
  printf '%s' "$1" | grep -o "\"$2\":[0-9]*" | tail -1 | sed 's/.*://'
}

# ── 1. 首拉：建立基线 ──
first="$(pull_once "$WORK/serve1.log")"
if [ "$(num "$first" failed)" = "0" ] && [ "$(num "$first" files)" = "7" ]; then
  ok "首拉 7 个文件、无失败项"
else
  bad "首拉应传 7 个文件且 failed:0" "$first"
fi

if cmp -s "$SRC/sub/big.bin" "$DST/sub/big.bin" && [ "$(cat "$DST/a.txt")" = "aaa" ]; then
  ok "首拉内容逐字节一致"
else
  bad "首拉内容不一致" "$(ls -lR "$DST" 2>/dev/null | head -5 | tr '\n' ' ')"
fi

# ── 2. 磁盘上还在的路径不许写墓碑（本命令只确认已发生的删除）──
host --delete a.txt --folder tree --db "$DB_A" --config "$CFG_A" > "$WORK/refuse.log" 2>&1
refuse_code=$?
if [ "$refuse_code" -eq 8 ]; then
  ok "文件仍在磁盘上时 --delete 拒绝（exit=8）"
else
  bad "--delete 应拒绝并返回 8" "实得 $refuse_code｜$(tail -1 "$WORK/refuse.log")"
fi

# ── 3. 删一个文件：墓碑 → 对端删除 + 版本库有副本 ──
rm -f "$SRC/a.txt"
del1="$(host --delete a.txt --folder tree --db "$DB_A" --config "$CFG_A" --json 2>&1)"
case "$del1" in
  *'"written":1'*) ok "本地写墓碑（1 条）" ;;
  *) bad "本地应写 1 条墓碑" "$del1" ;;
esac

second="$(pull_once "$WORK/serve2.log")"
expect_deleted="${EXPECT_DELETED_COUNT_OVERRIDE:-1}"
if [ "$(num "$second" deleted)" = "$expect_deleted" ]; then
  ok "对端删除 1 个文件（deleted=$expect_deleted）"
else
  bad "对端应删 $expect_deleted 个" "deleted=$(num "$second" deleted)｜$second"
fi

if [ ! -f "$DST/a.txt" ]; then
  ok "被删文件确实从磁盘消失"
else
  bad "文件仍在" "$DST/a.txt"
fi

backup="$(ls "$DST/.fsync-versions/tree/a.txt/"*.txt 2>/dev/null | head -1)"
if [ -n "$backup" ] && [ "$(cat "$backup")" = "aaa" ]; then
  ok "删除前内容已进版本库（可恢复）"
else
  bad "版本库里没有 a.txt 的副本" "$(ls -R "$DST/.fsync-versions" 2>/dev/null | head -5 | tr '\n' ' ')"
fi

if [ "$(num "$second" tombstonesWritten)" = "1" ]; then
  ok "对端索引也落了墓碑（下一轮不会再拉回来）"
else
  bad "对端应落 1 条墓碑" "$second"
fi

# ── 4. 幂等：再拉一次不该重复删 ──
third="$(pull_once "$WORK/serve3.log")"
if [ "$(num "$third" deleted)" = "0" ] && [ "$(num "$third" wouldDelete)" = "0" ]; then
  ok "二次拉取 0 删除（幂等）"
else
  bad "二次拉取应 0 删除" "deleted=$(num "$third" deleted) wouldDelete=$(num "$third" wouldDelete)｜$third"
fi

# ── 5. G5：一次删 5 个 → 拦住，且文件仍在 ──
for f in b c d e f; do
  rm -f "$SRC/$f.txt"
  host --delete "$f.txt" --folder tree --db "$DB_A" --config "$CFG_A" > /dev/null 2>&1
done

blocked="$(pull_once "$WORK/serve4.log")"
# 本地此时 6 个文件（去掉 a），删 5 个 → 过半且 total<50 → 必须确认。
if [ "$(num "$blocked" deleted)" = "0" ] && [ "$(num "$blocked" blockedDeletes)" = "5" ]; then
  ok "超阈值被拦住（blockedDeletes=5，deleted=0）"
else
  bad "应拦住 5 条删除" "deleted=$(num "$blocked" deleted) blocked=$(num "$blocked" blockedDeletes)｜$blocked"
fi

still=0
for f in b c d e f; do
  [ -f "$DST/$f.txt" ] && still=$((still + 1))
done
if [ "$still" -eq 5 ]; then
  ok "被拦住时文件一个都没删（保护的证词）"
else
  bad "被拦住却删掉了文件" "remaining=$still"
fi

# ── 6. --allow-deletes 放行（一次性确认）──
allowed="$(pull_once "$WORK/serve5.log" --allow-deletes)"
if [ "$(num "$allowed" deleted)" = "5" ] && [ "$(num "$allowed" blockedDeletes)" = "0" ]; then
  ok "--allow-deletes 放行（deleted=5）"
else
  bad "--allow-deletes 应删 5 条" "deleted=$(num "$allowed" deleted)｜$allowed"
fi

gone=0
for f in b c d e f; do
  [ -f "$DST/$f.txt" ] || gone=$((gone + 1))
done
if [ "$gone" -eq 5 ]; then
  ok "放行后 5 个文件都删掉了"
else
  bad "放行后仍有文件残留" "gone=$gone"
fi

# ── 7. 目录删除：子项先删、目录删空后才删（必须带 --allow-deletes，此时 2/2 过半）──
rm -rf "$SRC/sub"
dir_tomb="$(host --delete sub --folder tree --db "$DB_A" --config "$CFG_A" --json 2>&1)"
case "$dir_tomb" in
  *'"kind":"dir"'*'"written":2'*) ok "目录删除写整棵子树墓碑（2 条）" ;;
  *) bad "目录应写 2 条墓碑（目录 + 文件）" "$dir_tomb" ;;
esac

dir_pull="$(pull_once "$WORK/serve6.log" --allow-deletes)"
if [ ! -e "$DST/sub" ] && [ "$(num "$dir_pull" deleted)" = "2" ]; then
  ok "对端先删文件再删空目录（deleted=2，目录消失）"
else
  bad "目录删除未生效" "deleted=$(num "$dir_pull" deleted) deferred=$(num "$dir_pull" deferred)｜$dir_pull"
fi

# ── 8. 版本库不能被扫描器当成业务内容 ──
left="$(host --scan "$WIN_DST" --db "$DB_B" --config "$CFG_B" --folder dcheck --json 2>&1)"
if [ "$(num "$left" files)" = "0" ]; then
  ok "版本库目录不会被当成业务内容（扫描 0 个文件）"
else
  bad "扫描把版本库算成了业务内容" "$left"
fi

MIN_CHECKS=17
summary
