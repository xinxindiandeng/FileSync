#!/usr/bin/env bash
# check-mode.sh —— 端到端断言同步根的方向模式真的在拦人（CORE-M08 的 mode 轴）。
#
# 它测的是**拒绝发生的位置**，不是"代码里有个 if"：
#   0.5 没有已配对设备时不加 --allow-unpaired → --serve 拒绝启动（共享策略不再默认放宽）；
#   1. sendOnly 的目录拒绝 --pull：退出码 2，且目标目录里没有多出文件；
#   2. receiveOnly 的目录允许 --pull：只收不发不是"什么都不收"；
#   3. receiveOnly 的目录拒绝 --serve：不向对端提供索引/块；
#   4. sendOnly 的目录允许 --serve：只发不发不是"什么都不发"；
#   5. receiveOnly 的目录拒绝 --delete：本地删除不被记成墓碑（否则会外传）；
#   6. 把模式改回 sendReceive 后同一条 --delete 立刻成功 → 证明第 5 项**确实没写**墓碑；
#   7. 配置里写未知 mode → 退出码 5（静默退回双向等于关掉安全开关）。
#
# 负向对照（见 docs/门禁说明.md）：
#   EXPECT_MODE_REFUSAL_OVERRIDE=0 → 第 2 项（拒绝后不落盘）FAIL，其余仍 PASS。
#   第 44 条：把 SharePolicy.Decide 的空集合分支改回"放行" → 第 0.5 项 FAIL。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-mode ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

cd "$ROOT" || exit 1

WORK="$ROOT/out/gate-mode/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
SRC="$WORK/src"
DST="$WORK/b/dst"
mkdir -p "$SRC" "$DST" "$WORK/a" "$WORK/b" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

printf 'hello mode\n' > "$SRC/a.txt"
printf 'second\n' > "$SRC/b.txt"
printf 'placeholder\n' > "$DST/keep.txt"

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
CFG_A="$WORK/a/fsync.json"
CFG_B="$WORK/b/fsync.json"
WIN_CFG_A="$(to_win "$CFG_A")"
WIN_CFG_B="$(to_win "$CFG_B")"

set_mode() {
  sed -i "s/\"mode\": \"[a-zA-Z]*\"/\"mode\": \"$2\"/" "$1"
}

num() {
  printf '%s' "$1" | grep -o "\"$2\":[0-9]*" | tail -1 | sed 's/.*://'
}

# ── 0. 两边各自落库（默认 sendReceive）──
scan_a="$(host --scan "$WIN_SRC" --db "$(to_win "$WORK/a/index.db")" --config "$WIN_CFG_A" --folder tree --json 2>&1)"
case "$scan_a" in
  *'"files":2'*) ok "源目录落库（2 个文件）" ;;
  *) bad "源目录应落 2 个文件" "$scan_a" ;;
esac

scan_b="$(host --scan "$WIN_DST" --db "$(to_win "$WORK/b/index.db")" --config "$WIN_CFG_B" --folder tree --json 2>&1)"
case "$scan_b" in
  *'"registered":true'*) ok "目标目录也注册成同步根（默认 sendReceive）" ;;
  *) bad "目标目录应注册" "$scan_b" ;;
esac

SERVE_PID=""
start_serve() {
  local log="$1" idfile="$2"
  : > "$idfile"
  # 必须直接后台化 dotnet：`host ... &` 会把 shell 函数放进子 shell，
  # $! 是子 shell 的 pid，kill 打不到真正的 daemon，--once 永远等不到连接就泄漏。
  dotnet "$DLL_REL" --serve --folder tree --db "$(to_win "$WORK/a/index.db")" --config "$WIN_CFG_A" --port 0 \
    --id-file "$(to_win "$idfile")" --once --allow-unpaired > "$log" 2>&1 &
  SERVE_PID=$!

  for _ in $(seq 1 200); do
    if [ -s "$idfile" ] && grep -q 'endpoint:' "$log"; then
      return 0
    fi
    if ! kill -0 "$SERVE_PID" 2>/dev/null; then
      return 1
    fi
    sleep 0.1
  done
  return 1
}

stop_serve() {
  if [ -n "$SERVE_PID" ]; then
    kill "$SERVE_PID" 2>/dev/null
    wait "$SERVE_PID" 2>/dev/null
    SERVE_PID=""
  fi
}

pull_into_b() {
  local idfile="$1"
  local peer port
  peer="$(cat "$idfile")"
  port="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$WORK/serve.log" | head -1)"
  host --pull 127.0.0.1 --port "$port" --peer-id "$peer" \
    --into "$WIN_DST" --db "$(to_win "$WORK/b/index.db")" --config "$WIN_CFG_B" --folder tree --json 2>&1
  return $?
}

# ── 0.5 未配对设备不再被默认放行 ──
# 这是本轮补的洞的**门禁级**证据：配置里没有 peers、白名单为空时，
# 以前共享策略退化为"不限制设备"，--serve 照常监听（绑 0.0.0.0 就是全网可读）。
# 现在必须显式 --allow-unpaired 才放行，否则启动即拒绝、且不打印 endpoint。
dotnet "$DLL_REL" --serve --folder tree --db "$(to_win "$WORK/a/index.db")" --config "$WIN_CFG_A" --port 0 --once \
  > "$WORK/serve-unpaired.log" 2>&1 &
unpaired_pid=$!
unpaired_code=99
for _ in $(seq 1 50); do
  if ! kill -0 "$unpaired_pid" 2>/dev/null; then
    wait "$unpaired_pid" 2>/dev/null
    unpaired_code=$?
    break
  fi
  sleep 0.1
done
if kill -0 "$unpaired_pid" 2>/dev/null; then
  kill "$unpaired_pid" 2>/dev/null
  wait "$unpaired_pid" 2>/dev/null
fi

# 断言用 ASCII 片段（allowUnpaired 出现在"修法"那一行）：中文匹配受 locale 影响，
# 门禁不能因为终端编码不同而变红或变绿。
if [ "$unpaired_code" -eq 2 ] \
  && grep -q 'allowUnpaired' "$WORK/serve-unpaired.log" \
  && ! grep -q 'endpoint:' "$WORK/serve-unpaired.log"; then
  ok "未配对设备不再默认放行：--serve 拒绝启动（exit=2，未监听）"
else
  bad "未配对设备应被拒（默认不放宽）" "exit=$unpaired_code｜$(tail -3 "$WORK/serve-unpaired.log" 2>/dev/null | tr '\n' ' ')"
fi

# ── 1. sendOnly 目录拒绝接收 ──
set_mode "$CFG_B" sendOnly
if start_serve "$WORK/serve.log" "$WORK/a/peer1.id"; then
  refused="$(pull_into_b "$WORK/a/peer1.id")"
  refused_code=$?
  stop_serve

  if [ "$refused_code" -eq 2 ] && printf '%s' "$refused" | grep -q 'sendOnly'; then
    ok "sendOnly 拒绝 --pull（exit=2）"
  else
    bad "sendOnly 应拒绝 --pull 并返回 2" "exit=$refused_code｜$refused"
  fi

  refusal_override="${EXPECT_MODE_REFUSAL_OVERRIDE:-1}"
  if [ "$refusal_override" = "1" ] && [ ! -f "$DST/a.txt" ] && [ ! -f "$DST/b.txt" ]; then
    ok "被拒绝的拉取没在目标目录留下文件"
  else
    bad "被拒绝的拉取不应落盘" "$(ls "$DST" 2>/dev/null | tr '\n' ' ')"
  fi
else
  stop_serve
  bad "sendOnly 场景的 --serve 没能就绪" "$(tail -3 "$WORK/serve.log" 2>/dev/null | tr '\n' ' ')"
fi

# ── 2. receiveOnly 允许接收（方向判定不能过宽）──
set_mode "$CFG_B" receiveOnly
if start_serve "$WORK/serve.log" "$WORK/a/peer2.id"; then
  accepted="$(pull_into_b "$WORK/a/peer2.id")"
  accepted_code=$?
  wait "$SERVE_PID" 2>/dev/null
  SERVE_PID=""

  if [ "$accepted_code" -eq 0 ] && [ "$(num "$accepted" failed)" = "0" ] && [ "$(num "$accepted" files)" = "2" ]; then
    ok "receiveOnly 允许 --pull（2 个文件，无失败）"
  else
    bad "receiveOnly 应允许 --pull" "exit=$accepted_code｜$accepted"
  fi

  if cmp -s "$SRC/a.txt" "$DST/a.txt" && cmp -s "$SRC/b.txt" "$DST/b.txt"; then
    ok "receiveOnly 落盘内容逐字节一致"
  else
    bad "receiveOnly 落盘内容不一致" "$(ls "$DST" 2>/dev/null | tr '\n' ' ')"
  fi
else
  stop_serve
  bad "receiveOnly 场景的 --serve 没能就绪" "$(tail -3 "$WORK/serve.log" 2>/dev/null | tr '\n' ' ')"
fi

# ── 3. receiveOnly 拒绝对外提供数据 ──
# 带 --allow-unpaired：让"拒绝"的唯一可能原因就是 receiveOnly，
# 而不是共享策略（这台机器没有已配对设备）。
set_mode "$CFG_A" receiveOnly
dotnet "$DLL_REL" --serve --folder tree --db "$(to_win "$WORK/a/index.db")" --config "$WIN_CFG_A" --port 0 --once \
  --allow-unpaired > "$WORK/serve-refused.log" 2>&1 &
refused_serve_pid=$!
refused_serve_code=99
for _ in $(seq 1 50); do
  if ! kill -0 "$refused_serve_pid" 2>/dev/null; then
    wait "$refused_serve_pid" 2>/dev/null
    refused_serve_code=$?
    break
  fi
  sleep 0.1
done
if kill -0 "$refused_serve_pid" 2>/dev/null; then
  kill "$refused_serve_pid" 2>/dev/null
  wait "$refused_serve_pid" 2>/dev/null
fi

if [ "$refused_serve_code" -eq 2 ] \
  && grep -q 'receiveOnly' "$WORK/serve-refused.log" \
  && ! grep -q 'endpoint:' "$WORK/serve-refused.log"; then
  ok "receiveOnly 拒绝 --serve（exit=2，未开始监听）"
else
  bad "receiveOnly 应拒绝 --serve 且不监听" "exit=$refused_serve_code｜$(tail -2 "$WORK/serve-refused.log" 2>/dev/null | tr '\n' ' ')"
fi

# ── 4. sendOnly 允许对外提供数据 ──
set_mode "$CFG_A" sendOnly
if start_serve "$WORK/serve-allowed.log" "$WORK/a/peer4.id"; then
  ok "sendOnly 允许 --serve（endpoint 已打印）"
  stop_serve
else
  stop_serve
  bad "sendOnly 应允许 --serve" "$(tail -3 "$WORK/serve-allowed.log" 2>/dev/null | tr '\n' ' ')"
fi

# ── 5. receiveOnly 拒绝传播本地删除 ──
set_mode "$CFG_A" receiveOnly
rm -f "$SRC/a.txt"
del_refused="$(host --delete a.txt --folder tree --db "$(to_win "$WORK/a/index.db")" --config "$WIN_CFG_A" 2>&1)"
del_refused_code=$?
if [ "$del_refused_code" -eq 2 ] && printf '%s' "$del_refused" | grep -q 'receiveOnly'; then
  ok "receiveOnly 拒绝 --delete（exit=2，未写墓碑）"
else
  bad "receiveOnly 应拒绝 --delete" "exit=$del_refused_code｜$del_refused"
fi

# ── 6. 改回双向后同一条删除成功 → 证明上面确实没写 ──
set_mode "$CFG_A" sendReceive
del_ok="$(host --delete a.txt --folder tree --db "$(to_win "$WORK/a/index.db")" --config "$WIN_CFG_A" --json 2>&1)"
if [ "$(num "$del_ok" written)" = "1" ]; then
  ok "改回 sendReceive 后 --delete 写入 1 条墓碑（前一步未落库）"
else
  bad "改回 sendReceive 后应写入 1 条墓碑" "$del_ok"
fi

# ── 7. 未知 mode 必须在配置层判死 ──
sed -i 's/"mode": "sendReceive"/"mode": "banana"/' "$CFG_A"
bad_mode_out="$(host --folders --config "$WIN_CFG_A" 2>&1)"
bad_mode_code=$?
if [ "$bad_mode_code" -eq 5 ] && printf '%s' "$bad_mode_out" | grep -q 'mode'; then
  ok "未知 mode → 退出码 5"
else
  bad "未知 mode 应返回 5" "exit=$bad_mode_code｜$bad_mode_out"
fi

MIN_CHECKS=11
summary