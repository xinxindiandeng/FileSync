#!/usr/bin/env bash
# check-share.sh —— 共享权限的**三层**是否真的分开生效（准入门禁）。
#
# 这一道测的是"拒绝发生在哪一层"，不是"代码里有个 if"：
#   1. 已配对设备能拉取 —— 准入门槛没有把正常路径一起掐死；
#   2. 已配对但不在共享白名单 → **exit 8 + Close 403**（能握手，所以拿得到原因），
#      且目标目录没有落盘（拒绝发生在发索引之前）；
#   3. 未配对设备 → **无法握手**：exit 6 + IdentityMismatch，服务端日志写出被拒的具体身份；
#   4. 同一份"没有 peers"的配置加 --allow-unpaired → 又能拉 —— 放宽是显式动作，不是默认。
#
# 为什么退出码就够当证据：8 只可能来自 Close 分支，7 才是超时。
# 所以"拿到 8"本身就证明**没有**走"等满 60 s 然后说对端没推索引"那条路。
#
# 负向对照（docs/门禁说明.md 第 45 条）：
#   把 serve 侧 AcceptAsync 的谓词改回 null（即旧行为：TLS 接受任意证书）→ 第 3 项 FAIL。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-share ==\n'

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

cd "$ROOT" || exit 1

WORK="$ROOT/out/gate-share/run-$(date +%Y%m%d-%H%M%S)-$$"
mkdir -p "$WORK/tree" "$WORK/a" "$WORK/b" "$WORK/c" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

printf 'hello share\n' > "$WORK/tree/a.txt"

to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

# JSON 里的 Windows 路径必须双写反斜杠，否则 \t \n 会被当成转义。
json_path() {
  local p
  p="$(to_win "$1")"
  printf '%s' "${p//\\/\\\\}"
}

host() { dotnet "$DLL_REL" "$@"; }

CFG_A="$WORK/a/fsync.json"
CFG_B="$WORK/b/fsync.json"
WIN_CFG_A="$(to_win "$CFG_A")"
WIN_CFG_B="$(to_win "$CFG_B")"
WIN_DB_A="$(to_win "$WORK/a/index.db")"

# ── 0. 先给 B 铸一份身份（拉取方 / 被拒的那一方）──
# 身份文件跟着配置文件走，所以"一个目录一个身份"就是天然的多设备模拟。
cat > "$CFG_B" <<EOF
{ "device": { "name": "gate-b" }, "folders": [] }
EOF

mkdir -p "$WORK/b/tree"
printf 'b own file\n' > "$WORK/b/tree/b.txt"
host --scan "$(to_win "$WORK/b/tree")" --db "$(to_win "$WORK/b/own.db")" --config "$WIN_CFG_B" --folder t --json >/dev/null 2>&1

B_ID_FILE="$WORK/b/peer.id"
: > "$B_ID_FILE"
dotnet "$DLL_REL" --serve --folder t --db "$(to_win "$WORK/b/own.db")" --config "$WIN_CFG_B" \
  --port 0 --id-file "$(to_win "$B_ID_FILE")" --once --allow-unpaired > "$WORK/b/mint.log" 2>&1 &
mint_pid=$!
for _ in $(seq 1 200); do
  [ -s "$B_ID_FILE" ] && break
  kill -0 "$mint_pid" 2>/dev/null || break
  sleep 0.1
done
kill "$mint_pid" 2>/dev/null
wait "$mint_pid" 2>/dev/null

if [ ! -s "$B_ID_FILE" ]; then
  bad "能铸出 B 的设备身份" "$(tail -3 "$WORK/b/mint.log" 2>/dev/null | tr '\n' ' ')"
  MIN_CHECKS=4
  summary
fi

B_ID="$(cat "$B_ID_FILE")"

# 一台"已配对但永远不会连上来"的设备：拿 B 的 id 改首字符。
# 只要求它是**另一个合法 id**（白名单非空才走"逐设备判定"这条分支）。
if [ "${B_ID:0:1}" = "0" ]; then _first="1"; else _first="0"; fi
OTHER_ID="$_first${B_ID:1}"

# A 的配置：peers 与 share 由调用方给，其余固定。
write_cfg_a() {
  local peers="$1" share="$2"
  cat > "$CFG_A" <<EOF
{
  "device": { "name": "gate-a" },
  "folders": [
    { "id": "t", "label": "t", "path": "$(json_path "$WORK/tree")", "mode": "sendReceive", "share": $share }
  ],
  "peers": [ $peers ]
}
EOF
}

# ── 0.6 A 侧先落库 ──
# --serve 发的是**库里的索引**，不扫描这台机器上"目录就是空的"：
# 那样第 1 项会以 exit=0 + files=0 通过，把"配对成功"证成一个假结论。
# 扫描用独立 config 路径，避免把手写的 peers/share 覆盖掉；
# 身份文件按**配置文件所在目录**落盘，所以它与后面的 --serve 是同一份身份。
host --scan "$(to_win "$WORK/tree")" --db "$WIN_DB_A" \
  --config "$(to_win "$WORK/a/scan.json")" --folder t --json >/dev/null 2>&1

SERVE_PID=""
start_serve() {
  local log="$1"
  local idfile="$WORK/a/peer.id"
  : > "$idfile"
  # 直接后台化 dotnet：`host ... &` 会把 shell 函数放进子 shell，$! 打不到真正的 daemon。
  dotnet "$DLL_REL" --serve --folder t --db "$WIN_DB_A" --config "$WIN_CFG_A" --port 0 \
    --id-file "$(to_win "$idfile")" --once > "$log" 2>&1 &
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

# $1=序号（独立的 into/db，避免上一轮的落盘影响下一轮）
pull_case() {
  local n="$1" peer port
  peer="$(cat "$WORK/a/peer.id")"
  port="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$WORK/serve$n.log" | head -1)"
  host --pull 127.0.0.1 --port "$port" --peer-id "$peer" \
    --into "$(to_win "$WORK/b/dst$n")" --db "$(to_win "$WORK/b/index$n.db")" \
    --config "$WIN_CFG_B" --folder t --json 2>&1
}

# ── 1. 已配对设备：正常路径必须仍然通 ──
write_cfg_a "{ \"deviceId\": \"$B_ID\", \"name\": \"b\" }" '{ "access": "read" }'
if start_serve "$WORK/serve1.log"; then
  out1="$(pull_case 1)"
  code1=$?
  stop_serve
  if [ "$code1" -eq 0 ] && [ -f "$WORK/b/dst1/a.txt" ]; then
    ok "已配对设备能拉取（准入门槛没掐死正常路径）"
  else
    bad "已配对设备应能拉取" "exit=$code1｜$(printf '%s' "$out1" | tail -2 | tr '\n' ' ')"
  fi
else
  stop_serve
  bad "配对场景 --serve 应能就绪" "$(tail -3 "$WORK/serve1.log" 2>/dev/null | tr '\n' ' ')"
fi

# ── 2. 已配对但不在共享白名单：能握手，所以必须拿到 403（而不是超时）──
write_cfg_a \
  "{ \"deviceId\": \"$B_ID\", \"name\": \"b\" }, { \"deviceId\": \"$OTHER_ID\", \"name\": \"other\" }" \
  "{ \"access\": \"read\", \"with\": [\"$OTHER_ID\"] }"
if start_serve "$WORK/serve2.log"; then
  out2="$(pull_case 2)"
  code2=$?
  stop_serve
  if [ "$code2" -eq 8 ] && printf '%s' "$out2" | grep -q 'Close 403' && [ ! -f "$WORK/b/dst2/a.txt" ]; then
    ok "已配对但不在白名单：Close 403（exit=8，未落盘、未等超时）"
  else
    bad "已配对但不在白名单应收到 Close 403" "exit=$code2｜$(printf '%s' "$out2" | tail -2 | tr '\n' ' ')"
  fi
else
  stop_serve
  bad "白名单场景 --serve 应能就绪" "$(tail -3 "$WORK/serve2.log" 2>/dev/null | tr '\n' ' ')"
fi

# ── 3. 未配对设备：连握手都不该完成 ──
# 证据主要落在**服务端**，原因见下：TLS 1.3 里服务端拒绝客户端证书时，
# 客户端往往已经认为握手完成了（校验结果晚一步到达），于是它看到的是 Hello 阶段失败
# （ProtocolMismatch），而不是 IdentityMismatch —— 这个原因在客户端侧**不可分辨**。
# 所以判据是：
#   * 拉取侧 exit=6（没连上，也没落盘）；
#   * 服务端日志写出被拒的**具体身份**，且**没有**打"接受连接失败：IdentityMismatch"
#     —— 后者是通用分支，说明"不知道拒的是谁"，等于日志里没法追。
write_cfg_a "{ \"deviceId\": \"$OTHER_ID\", \"name\": \"other\" }" '{ "access": "read" }'
if start_serve "$WORK/serve3.log"; then
  out3="$(pull_case 3)"
  code3=$?
  stop_serve
  if [ "$code3" -eq 6 ] \
    && [ ! -f "$WORK/b/dst3/a.txt" ] \
    && grep -q "${B_ID:0:16}" "$WORK/serve3.log" \
    && ! grep -q 'IdentityMismatch' "$WORK/serve3.log"; then
    ok "未配对设备握手即失败（exit=6，服务端记下了被拒身份）"
  else
    bad "未配对设备应无法握手" "exit=$code3｜serve=$(tail -2 "$WORK/serve3.log" 2>/dev/null | tr '\n' ' ')｜$(printf '%s' "$out3" | tail -1)"
  fi
else
  stop_serve
  bad "未配对场景 --serve 应能就绪" "$(tail -3 "$WORK/serve3.log" 2>/dev/null | tr '\n' ' ')"
fi

# ── 4. 显式放宽：TLS 与共享闸同时放开，才算"临时发布"真的可用 ──
# 用"没有 peers + allowUnpaired"这一组，正是文档里给临时发布的那份配置。
write_cfg_a "" '{ "access": "read", "allowUnpaired": true }'
if start_serve "$WORK/serve4.log"; then
  out4="$(pull_case 4)"
  code4=$?
  stop_serve
  if [ "$code4" -eq 0 ] && [ -f "$WORK/b/dst4/a.txt" ] && grep -q 'allowUnpaired' "$WORK/serve4.log"; then
    ok "显式 allowUnpaired 时未配对设备可拉（放宽是显式动作）"
  else
    bad "allowUnpaired 应同时放开 TLS 与共享闸" "exit=$code4｜$(printf '%s' "$out4" | tail -2 | tr '\n' ' ')"
  fi
else
  stop_serve
  bad "放宽场景 --serve 应能就绪" "$(tail -3 "$WORK/serve4.log" 2>/dev/null | tr '\n' ' ')"
fi

MIN_CHECKS=4
summary
