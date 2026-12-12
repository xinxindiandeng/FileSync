#!/usr/bin/env bash
# check-conflict.sh —— 端到端断言"并发修改两份都保得住，且两端名字收敛"（ENGN-M05 + ENGN-M07 写侧）。
#
# 它测的是**行为**，不是"代码写没写"：
#   1. 两侧各自修改同一文件后，败方被改成确定性冲突名，原名下换成对端内容；
#   2. 败方内容在改名前进版本库（可恢复），且冲突副本进了索引（会被同步出去）；
#   3. 反向拉取把冲突副本带到胜方，两侧文件名集合完全相等（P0-4 收敛）；
#   4. 再拉一次 0 传输、0 冲突（幂等）；
#   5. 冲突证据（两侧设备/大小/全文哈希）可被 CLI 读回；
#   6. `--resolve-conflict ... --choice local` 把败方恢复成原名内容，并清掉冲突副本；
#   7. 已裁决的冲突再裁决返回 3（状态已变，不是成功）。
#
# 负向对照（见 docs/门禁说明.md）：
#   EXPECT_CONFLICT_COPIES_OVERRIDE=0 → 第 2 项 FAIL（其余仍 PASS）。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-conflict ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

cd "$ROOT" || exit 1

WORK="$ROOT/out/gate-conflict/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
SRC="$WORK/a/tree"
DST="$WORK/b/dst"
mkdir -p "$SRC" "$WORK/a" "$WORK/b" "$DST" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

printf 'baseline' > "$SRC/doc.txt"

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
  *'"files":1'*) ok "源目录落库（1 个文件）" ;;
  *) bad "源目录应落 1 个文件" "$scan" ;;
esac

start_serve() {
  local db="$1" cfg="$2" log="$3" idfile="$4"
  # 直接后台化 dotnet：经 shell 函数后台化时 $! 是子 shell，wait 立刻返回、kill 打不到 daemon。
  dotnet "$DLL_REL" --serve --folder tree --db "$db" --config "$cfg" --port 0 \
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

# pull_from <serve_db> <serve_cfg> <pull_db> <pull_cfg> <into> <log> [额外参数...]
pull_from() {
  local sdb="$1" scfg="$2" pdb="$3" pcfg="$4" into="$5" log="$6"
  shift 6
  local idfile="${log%.log}.id"

  if ! start_serve "$sdb" "$scfg" "$log" "$idfile"; then
    printf '{"error":"serve-not-ready"}'
    return 1
  fi

  local peer port
  peer="$(cat "$idfile")"
  port="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$log" | head -1)"

  host --pull 127.0.0.1 --port "$port" --peer-id "$peer" \
    --into "$into" --db "$pdb" --config "$pcfg" --folder tree --json "$@" 2>&1
  local code=$?
  wait $SERVE_PID 2>/dev/null
  return $code
}

num() {
  printf '%s' "$1" | grep -o "\"$2\":[0-9]*" | tail -1 | sed 's/.*://'
}

# ── 1. 首拉：建立基线 ──
first="$(pull_from "$DB_A" "$CFG_A" "$DB_B" "$CFG_B" "$WIN_DST" "$WORK/serve1.log")"
if [ "$(num "$first" failed)" = "0" ] && [ "$(num "$first" files)" = "1" ]; then
  ok "首拉 1 个文件，无失败项"
else
  bad "首拉应传 1 个文件且 failed:0" "$first"
fi
[ "$(cat "$DST/doc.txt")" = "baseline" ] && ok "首拉内容一致" || bad "首拉内容不一致" "$(cat "$DST/doc.txt")"

# ── 2. 两侧并发修改：A 的 mtime 更新（胜方），B 为败方 ──
printf 'winner-from-A' > "$SRC/doc.txt"
printf 'loser-from-B-longer' > "$DST/doc.txt"
touch -d '2026-11-22T10:00:00Z' "$SRC/doc.txt"
touch -d '2026-11-21T10:00:00Z' "$DST/doc.txt"

host --scan "$WIN_SRC" --db "$DB_A" --config "$CFG_A" --folder tree > /dev/null 2>&1
host --scan "$WIN_DST" --db "$DB_B" --config "$CFG_B" --folder tree > /dev/null 2>&1

second="$(pull_from "$DB_A" "$CFG_A" "$DB_B" "$CFG_B" "$WIN_DST" "$WORK/serve2.log")"
expect_copies="${EXPECT_CONFLICT_COPIES_OVERRIDE:-1}"
if [ "$(num "$second" conflicts)" = "1" ] && [ "$(num "$second" conflictCopies)" = "$expect_copies" ]; then
  ok "检测 1 条冲突，保留 1 份副本（conflictCopies=$expect_copies）"
else
  bad "应检测 1 条冲突并保留 $expect_copies 份副本" \
    "conflicts=$(num "$second" conflicts) copies=$(num "$second" conflictCopies)｜$second"
fi

if [ "$(num "$second" failed)" = "0" ] && [ "$(cat "$DST/doc.txt")" = "winner-from-A" ]; then
  ok "原名下已换成对端（胜方）内容"
else
  bad "原名内容应为 winner-from-A" "failed=$(num "$second" failed)｜$(cat "$DST/doc.txt")｜$second"
fi

conflict="$(find "$DST" -maxdepth 1 -type f -name 'doc.sync-conflict-*.txt' -print -quit)"
if [ -n "$conflict" ] && [ "$(cat "$conflict")" = "loser-from-B-longer" ]; then
  ok "败方副本按确定性名字保留（内容未丢）"
else
  bad "没有找到内容正确的冲突副本" "conflict=$conflict｜$(ls -1 "$DST" | tr '\n' ' ')"
fi

backup="$(find "$DST/.fsync-versions/tree/doc.txt" -type f 2>/dev/null | head -1)"
if [ -n "$backup" ] && [ "$(cat "$backup")" = "loser-from-B-longer" ]; then
  ok "改名前进版本库（可恢复）"
else
  bad "版本库里没有败方副本" "$(ls -R "$DST/.fsync-versions" 2>/dev/null | head -5 | tr '\n' ' ')"
fi

# ── 3. 反向拉取：冲突副本同步到 A，两侧文件名集合相等 ──
third="$(pull_from "$DB_B" "$CFG_B" "$DB_A" "$CFG_A" "$WIN_SRC" "$WORK/serve3.log")"
if [ "$(num "$third" failed)" = "0" ] && [ "$(num "$third" files)" = "1" ] && [ "$(num "$third" conflicts)" = "0" ]; then
  ok "反向拉取只带冲突副本（1 个文件、0 冲突）"
else
  bad "反向拉取应只传 1 个文件且无冲突" "$third"
fi

names_a="$(cd "$SRC" && ls -1 | grep -v '^\.' | sort)"
names_b="$(cd "$DST" && ls -1 | grep -v '^\.' | sort)"
if [ -n "$names_a" ] && [ "$names_a" = "$names_b" ]; then
  ok "两侧文件名集合完全相等（P0-4 收敛）"
else
  bad "两侧文件名不一致" "A=[$(printf '%s' "$names_a" | tr '\n' ' ')] B=[$(printf '%s' "$names_b" | tr '\n' ' ')]"
fi

if [ "$(cat "$SRC/doc.txt")" = "winner-from-A" ] \
   && [ "$(cat "$SRC/$(basename "$conflict")")" = "loser-from-B-longer" ]; then
  ok "两侧两份内容逐字节一致"
else
  bad "冲突副本内容在 A 侧不一致" "$(ls -1 "$SRC" | tr '\n' ' ')"
fi

# ── 4. 幂等：再拉一次 0 传输、0 冲突 ──
fourth="$(pull_from "$DB_A" "$CFG_A" "$DB_B" "$CFG_B" "$WIN_DST" "$WORK/serve4.log")"
if [ "$(num "$fourth" files)" = "0" ] && [ "$(num "$fourth" conflicts)" = "0" ] \
   && [ "$(num "$fourth" conflictCopies)" = "0" ]; then
  ok "再拉一次 0 文件、0 冲突（幂等）"
else
  bad "二次拉取应 0 传输" \
    "files=$(num "$fourth" files) conflicts=$(num "$fourth" conflicts) copies=$(num "$fourth" conflictCopies)｜$fourth"
fi

# ── 5. 冲突证据：两侧设备/大小/全文哈希（只读查询）──
evidence="$(host --conflicts --db "$DB_B" --config "$CFG_B" --json 2>&1)"
local_hash="$(printf 'loser-from-B-longer' | sha256sum | cut -d' ' -f1)"
remote_hash="$(printf 'winner-from-A' | sha256sum | cut -d' ' -f1)"

if [ "$(num "$evidence" count)" = "1" ] \
   && [ "$(num "$evidence" localSize)" = "19" ] \
   && [ "$(num "$evidence" remoteSize)" = "13" ]; then
  ok "冲突证据：两侧大小来自实际文件"
else
  bad "冲突证据的大小不对" "$evidence"
fi

if printf '%s' "$evidence" | grep -q "\"localHash\":\"$local_hash\"" \
   && printf '%s' "$evidence" | grep -q "\"remoteHash\":\"$remote_hash\""; then
  ok "冲突证据：两侧全文哈希与内容一致"
else
  bad "冲突证据的哈希不匹配" "local=$local_hash remote=$remote_hash｜$evidence"
fi

if printf '%s' "$evidence" | grep -q '"localDevice":"[^"]\+"' \
   && printf '%s' "$evidence" | grep -q '"remoteDevice":"[^"]\+"'; then
  ok "冲突证据：两侧设备 ID 均已记录"
else
  bad "冲突证据缺设备 ID" "$evidence"
fi

# ── 6. CLI 裁决：保留本地（把败方恢复成原名内容）──
conflict_id="$(printf '%s' "$second" | sed -n 's/.*"conflictIds":\[\([0-9]*\).*/\1/p')"
if [ -n "$conflict_id" ]; then
  resolved="$(host --resolve-conflict "$conflict_id" --choice local --db "$DB_B" --config "$CFG_B" --json 2>&1)"
  case "$resolved" in
    *'"resolved":true'*) ok "CLI 裁决 KeepLocal 成功（id=$conflict_id）" ;;
    *) bad "CLI 裁决应成功" "$resolved" ;;
  esac

  if [ "$(cat "$DST/doc.txt")" = "loser-from-B-longer" ] \
     && [ ! -f "$DST/$(basename "$conflict")" ]; then
    ok "KeepLocal 后原名是本地内容、冲突副本已清掉"
  else
    bad "KeepLocal 未按预期落地" "$(ls -1 "$DST" | tr '\n' ' ')"
  fi

  host --resolve-conflict "$conflict_id" --choice local --db "$DB_B" --config "$CFG_B" > "$WORK/resolve2.log" 2>&1
  if [ "$?" -eq 3 ]; then
    ok "已裁决的冲突再裁决返回 3（状态已变）"
  else
    bad "重复裁决应返回 3" "$(tail -1 "$WORK/resolve2.log")"
  fi
else
  bad "拉取输出里没有 conflictIds" "$second"
fi

MIN_CHECKS=17
summary