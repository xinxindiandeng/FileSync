#!/usr/bin/env bash
# check-bigfile.sh —— 大文件传输门禁（P1-1 / P1-2 的证词）。
#
# 为什么单独一道：check-transfer 只传 2 MiB，用的是 CDC 第 1/2 档（Max ≤ 1 MiB），
# 所以"块比帧还大"这个缺陷在 600+ 条断言下潜伏了整整一轮。本门禁专门跨过 256 MiB
# 门槛（第 4 档：1M/4M/16M），让"块长上限"和"帧上限"这两条常量真的碰面。
#
# 断言的是行为：
#   1. 300 MiB 的文件能一次拉完，没有失败项；
#   2. 传输字节恰好等于文件大小（既不少传，也没重传）；
#   3. 落盘逐字节一致（cmp 自己读文件，不信程序自报）；
#   4. 确实被切成了很多块（> 30 块；否则说明整文件一块，测不到第 4 档）；
#   5. 二次拉取 0 块 0 字节（大文件的版本比较同样生效）；
#   6. 服务端应答块数 = 客户端块数（大块没有在写泵里被丢掉）。
#
# 覆盖 / 不覆盖：
#   覆盖：回环 TLS 上 300 MiB 真传、第 4 档 CDC、块/帧上限一致性、内存峰值粗验（不 OOM）。
#   不覆盖：跨机器带宽、断点续传（STOR-M04/M07 未接）、多设备并发。
#
# 负向对照（已做，见 docs/门禁说明.md）：
#   BIGFILE_MIB=300 + 未修上限 → 首拉 failed>0（写泵拒绝 8 MiB 以上的块）。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-bigfile ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

cd "$ROOT" || exit 1

# 256 MiB 是第 4 档的入口；默认 300 MiB 留一点余量，避免刚好卡在边界上。
MIB="${BIGFILE_MIB:-300}"
if [ "$MIB" -lt 257 ]; then
  printf '  注意：BIGFILE_MIB=%s < 257，测不到 CDC 第 4 档\n' "$MIB"
fi
BYTES=$((MIB * 1024 * 1024))

WORK="$ROOT/out/gate-bigfile/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
SRC="$WORK/src"
DST="$WORK/b/dst"
mkdir -p "$SRC" "$WORK/a" "$WORK/b" "$DST" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

# 随机内容：全零文件会让 CDC 行为与实际数据不同（切点分布），而且哈希/压缩路径可能被特化。
head -c "$BYTES" /dev/urandom > "$SRC/huge.bin" || {
  bad "生成 ${MIB} MiB 测试文件" "$SRC/huge.bin"
  MIN_CHECKS=1
  summary
}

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

# ── 0. 源目录落库（这一步会算 300 MiB 的块表，是冷启动路径的真实写照）──
scan_start=$(date +%s)
scan="$(host --scan "$WIN_SRC" --db "$DB_A" --config "$CFG_A" --folder tree --json 2>&1)"
scan_code=$?
scan_secs=$(( $(date +%s) - scan_start ))
case "$scan" in
  *'"files":1'*) ok "源目录落库（1 个文件，${scan_secs}s）" ;;
  *) bad "源目录应落 1 个文件" "exit=$scan_code｜$scan" ;;
esac

start_serve() {
  local log="$1" idfile="$2"
  dotnet "$DLL_REL" --serve --folder tree --db "$DB_A" --config "$CFG_A" --port 0 \
    --id-file "$(to_win "$idfile")" --once --allow-unpaired > "$log" 2>&1 &
  SERVE_PID=$!

  # 大文件的索引构建比 2 MiB 慢一个量级，等到 120 s（小文件场景仍会提前返回）。
  local i=0
  while [ "$i" -lt 1200 ]; do
    if [ -s "$idfile" ] && grep -q 'endpoint:' "$log"; then
      return 0
    fi
    sleep 0.1
    i=$((i + 1))
  done
  return 1
}

if start_serve "$WORK/serve.log" "$WORK/a/peer.id"; then
  ok "--serve 起来并打印 endpoint"
else
  bad "--serve 未能就绪" "$(tail -3 "$WORK/serve.log" 2>/dev/null | tr '\n' ' ')"
  MIN_CHECKS=1
  summary
fi

PEER_ID="$(cat "$WORK/a/peer.id")"
PORT="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$WORK/serve.log" | head -1)"
if [ -n "$PEER_ID" ] && [ -n "$PORT" ]; then
  ok "对端指纹与端口可读（port=$PORT）"
else
  bad "指纹/端口解析失败" "peer=$PEER_ID port=$PORT"
fi

# ── 1. 第一次拉取（这就是修之前会红的那一项）──
pull_start=$(date +%s)
first="$(host --pull 127.0.0.1 --port "$PORT" --peer-id "$PEER_ID" \
  --into "$WIN_DST" --db "$DB_B" --config "$CFG_B" --folder tree --json 2>&1)"
first_code=$?
pull_secs=$(( $(date +%s) - pull_start ))
wait $SERVE_PID 2>/dev/null
serve_code=$?

case "$first" in
  *'"failed":0'*) ok "首拉无失败项（exit=$first_code，${pull_secs}s）" ;;
  *) bad "首拉应有 failed:0" "exit=$first_code｜$(printf '%s' "$first" | tail -c 400)" ;;
esac

bytes="$(printf '%s' "$first" | grep -o '"bytes":[0-9]*' | tail -1 | sed 's/.*://')"
expect_bytes="${EXPECT_BIGFILE_BYTES_OVERRIDE:-$BYTES}"
if [ "$bytes" = "$expect_bytes" ]; then
  ok "传输字节 = $expect_bytes（与文件大小一致）"
else
  bad "传输字节应为 $expect_bytes" "实得 $bytes｜$(printf '%s' "$first" | tail -c 300)"
fi

files="$(printf '%s' "$first" | grep -o '"files":[0-9]*' | tail -1 | sed 's/.*://')"
if [ "$files" = "1" ]; then
  ok "提交 1 个文件"
else
  bad "应提交 1 个文件" "实得 $files｜$(printf '%s' "$first" | tail -c 300)"
fi

# ── 2. 内容逐字节一致（cmp 会自己读文件，不依赖程序自报）──
if cmp -s "$SRC/huge.bin" "$DST/huge.bin"; then
  ok "落盘内容与源逐字节一致（${MIB} MiB）"
else
  bad "内容不一致" "$(ls -l "$DST" 2>/dev/null | head -3 | tr '\n' ' ')"
fi

blocks="$(printf '%s' "$first" | grep -o '"blocks":[0-9]*' | tail -1 | sed 's/.*://')"
if [ -n "$blocks" ] && [ "$blocks" -ge 30 ]; then
  ok "确实按块传输（$blocks 块，第 4 档 CDC）"
else
  bad "块数应为 30 以上（否则没测到第 4 档）" "实得 $blocks"
fi

if [ "$serve_code" -eq 0 ]; then
  ok "--serve --once 单连接后退出码 0"
else
  bad "--serve 退出码应为 0" "实得 $serve_code｜$(tail -3 "$WORK/serve.log" | tr '\n' ' ')"
fi

served="$(sed -n 's/.*应答块 \([0-9]*\).*/\1/p' "$WORK/serve.log" | tail -1)"
if [ -n "$served" ] && [ "$served" = "$blocks" ]; then
  ok "服务端应答块数 = 拉取方块数（$served）"
else
  bad "服务端块账目对不上（大块可能被写泵丢掉了）" "served=$served 客户端=$blocks"
fi

# ── 3. 第二次拉取：版本相同 → 0 块 0 字节 ──
if start_serve "$WORK/serve2.log" "$WORK/a/peer2.id"; then
  PEER2="$(cat "$WORK/a/peer2.id" 2>/dev/null)"
  PORT2="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$WORK/serve2.log" | head -1)"
  second="$(host --pull 127.0.0.1 --port "$PORT2" --peer-id "$PEER2" \
    --into "$WIN_DST" --db "$DB_B" --config "$CFG_B" --folder tree --json 2>&1)"
  wait $SERVE_PID 2>/dev/null

  case "$second" in
    *'"blocks":0,"bytes":0,'* | *'"blocks":0,"bytes":0}'*)
      ok "二次拉取 0 块 0 字节（版本比较在大文件上同样生效）" ;;
    *) bad "二次拉取应为 0 字节" "$(printf '%s' "$second" | tail -c 300)" ;;
  esac
else
  bad "第二次 --serve 未能就绪" "$(tail -3 "$WORK/serve2.log" 2>/dev/null | tr '\n' ' ')"
fi

MIN_CHECKS=9
summary
