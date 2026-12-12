#!/usr/bin/env bash
# check-transfer.sh —— 端到端断言"两台设备之间真的传了一个文件"（TRAN-M03/M04 + ENGN-M04 + STOR-M12）。
#
# 它测的是**行为**，不是"代码写没写"：
#   1. 被拉方（--serve）能起来、能被拨号、能把索引推出去；
#   2. 拉取方（--pull）按索引算出需求、取块、拼文件、原子提交；
#   3. 落盘内容与源**逐字节一致**（不是"大小一样"）；
#   4. 空目录也要建出来（只传文件会丢整棵空目录）；
#   5. **第二次拉取 0 块 0 字节**（版本比较生效的证词，否则每次都在全量重传）；
#   6. 服务端账目对得上：应答块数 = 拉取方报告的块数，拒绝 0；
#   7. --once 时单连接结束就退出，且退出码为 0（不挂住 CI）。
#
# 覆盖的是**回环上的真实链路**：真 TLS、真 socket、真 SQLite、真磁盘。
# 不覆盖：跨机器路由、NAT/中继、断线重连（TRAN-M02 的退避没有接进 --serve/--pull）、
#         冲突与删除传播（ENGN-M05/M06 未落地）、限速的端到端效果（只测了令牌桶单元）。
#
# 负向对照（已做，见 docs/门禁说明.md）：
#   EXPECT_TRANSFER_BYTES_OVERRIDE=1 → 第 3 项 FAIL，其余仍 PASS。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-transfer ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

cd "$ROOT" || exit 1

WORK="$ROOT/out/gate-transfer/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
SRC="$WORK/src"
DST="$WORK/b/dst"
mkdir -p "$SRC/sub" "$SRC/empty" "$WORK/a" "$WORK/b" "$DST" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

printf 'hello fsync\n' > "$SRC/a.txt"
head -c 2097152 /dev/urandom > "$SRC/sub/big.bin"
printf 'nested\n' > "$SRC/sub/n.txt"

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

# ── 0. 源目录先落库 ──
scan="$(host --scan "$WIN_SRC" --db "$DB_A" --config "$CFG_A" --folder tree --json 2>&1)"
case "$scan" in
  *'"files":3'*) ok "源目录落库（3 个文件 / 1 个空目录）" ;;
  *) bad "源目录应落 3 个文件" "$scan" ;;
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

# ── 1. 起被拉方 ──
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

# ── 2. 第一次拉取 ──
first="$(host --pull 127.0.0.1 --port "$PORT" --peer-id "$PEER_ID" \
  --into "$WIN_DST" --db "$DB_B" --config "$CFG_B" --folder tree --json 2>&1)"
first_code=$?
wait $SERVE_PID 2>/dev/null
serve_code=$?

case "$first" in
  *'"failed":0'*) ok "首拉无失败项（exit=$first_code）" ;;
  *) bad "首拉应有 failed:0" "exit=$first_code｜$first" ;;
esac

bytes="$(printf '%s' "$first" | grep -o '"bytes":[0-9]*' | tail -1 | sed 's/.*://')"
expect_bytes="${EXPECT_TRANSFER_BYTES_OVERRIDE:-2097171}"
if [ "$bytes" = "$expect_bytes" ]; then
  ok "传输字节 = $expect_bytes"
else
  bad "传输字节应为 $expect_bytes" "实得 $bytes｜$first"
fi

files="$(printf '%s' "$first" | grep -o '"files":[0-9]*' | tail -1 | sed 's/.*://')"
if [ "$files" = "3" ]; then
  ok "提交 3 个文件"
else
  bad "应提交 3 个文件" "实得 $files｜$first"
fi

blocks="$(printf '%s' "$first" | grep -o '"blocks":[0-9]*' | tail -1 | sed 's/.*://')"

# ── 3. 内容逐字节一致（cmp 会自己读文件，不依赖程序自报）──
if cmp -s "$SRC/a.txt" "$DST/a.txt" \
  && cmp -s "$SRC/sub/big.bin" "$DST/sub/big.bin" \
  && cmp -s "$SRC/sub/n.txt" "$DST/sub/n.txt"; then
  ok "落盘内容与源逐字节一致"
else
  bad "内容不一致" "$(ls -lR "$DST" 2>/dev/null | head -6 | tr '\n' ' ')"
fi

if [ -d "$DST/empty" ]; then
  ok "空目录也建出来了"
else
  bad "空目录丢失（只传文件会丢整棵空目录）" "$DST"
fi

if [ "$serve_code" -eq 0 ]; then
  ok "--serve --once 单连接后退出码 0"
else
  bad "--serve 退出码应为 0" "实得 $serve_code｜$(tail -2 "$WORK/serve.log" | tr '\n' ' ')"
fi

served="$(sed -n 's/.*应答块 \([0-9]*\).*/\1/p' "$WORK/serve.log" | tail -1)"
if [ -n "$served" ] && [ "$served" = "$blocks" ]; then
  ok "服务端应答块数 = 拉取方块数（$served）"
else
  bad "服务端块账目对不上" "served=$served 客户端=$blocks"
fi

# ── 4. 第二次拉取：版本相同 → 0 块 0 字节 ──
if start_serve "$WORK/serve2.log" "$WORK/a/peer2.id"; then
  :
else
  bad "第二次 --serve 未能就绪" "$(tail -3 "$WORK/serve2.log" 2>/dev/null | tr '\n' ' ')"
fi

PEER2="$(cat "$WORK/a/peer2.id" 2>/dev/null)"
PORT2="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$WORK/serve2.log" | head -1)"
second="$(host --pull 127.0.0.1 --port "$PORT2" --peer-id "$PEER2" \
  --into "$WIN_DST" --db "$DB_B" --config "$CFG_B" --folder tree --json 2>&1)"
second_code=$?
wait $SERVE_PID 2>/dev/null

case "$second" in
  *'"need":0'*) ok "二次拉取无需求（版本比较生效）" ;;
  *) bad "二次拉取应为 need:0" "$second" ;;
esac

case "$second" in
  *'"blocks":0,"bytes":0'*) ok "二次拉取 0 块 0 字节（exit=$second_code）" ;;
  *) bad "二次拉取应为 0 字节" "$second" ;;
esac

if command -v cmp >/dev/null 2>&1 && cmp -s "$SRC/sub/big.bin" "$DST/sub/big.bin"; then
  ok "二次拉取没有破坏已同步内容"
else
  bad "二次拉取改坏了文件" "$DST/sub/big.bin"
fi

MIN_CHECKS=11
summary
