#!/usr/bin/env bash
# bench-transfer.sh —— B6 吞吐基准：**先量，再改**。
#
# 它不是一个门禁（不进 run-all）：基准会因为同事在跑编译、杀毒在扫盘、CPU 降频而抖动，
# 拿它当"必须绿"的卡口，结果就是大家学会重跑而不是看数。它只回答一个问题：
# 「这一批改动到底快了没有，快在 CPU 上还是快在等待上」。
#
# 为什么同时报墙钟与 CPU：
#   墙钟 = CPU + 等磁盘 + 等内核 + 等 TCP 窗口。只盯墙钟会把"服务端串行"错认成"网络慢"；
#   只盯 CPU 会把"少复制一次"错认成"没收益"（等待时间不会因为少复制而减少，拷贝会）。
#   两个数一起看，才知道 P2-1（并发）、P2-14（CRC）、P2-15（复制）各自值多少。
#
# 测的是什么：1 GiB 单文件，走**真链路**（真 TLS、真 socket、真磁盘、真 SQLite），
#             `--pull` 的 transferMs/CPU 与 `--serve` 的连接统计都由被测进程自己报。
# 不测什么：
#   - 回环 → 不覆盖真实 RTT、丢包、带宽上限（那要两台机器，见 docs/门禁说明.md 的"未验证"）；
#   - 源文件在页缓存里 → 测的是复制/哈希/加密，不是磁头寻道；
#   - 小文件密集场景（P2-12）另算，本脚本只测单大文件，避免把两种瓶颈混成一个数。
#
# 用法：
#   tools/bench-transfer.sh                     # 3 轮，标签 = git 短 sha
#   BENCH_LABEL=before tools/bench-transfer.sh  # 命名一个基线，供之后对比
#   BENCH_COMPARE=before tools/bench-transfer.sh # 跑完与 before 那次对比
#   BENCH_MIB=512 BENCH_RUNS=1 tools/bench-transfer.sh
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
. "$ROOT/tools/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

DLL_REL="src/FileSync.Host/bin/Release/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  printf '缺少 %s —— 先 dotnet build -c Release src/FileSync.Host\n' "$DLL_REL"
  exit 2
fi

MIB="${BENCH_MIB:-1024}"
RUNS="${BENCH_RUNS:-3}"
BYTES_EXPECT=$(( MIB * 1024 * 1024 ))
LABEL="${BENCH_LABEL:-$(cd "$ROOT" && git rev-parse --short HEAD 2>/dev/null || echo manual)}"
COMPARE="${BENCH_COMPARE:-}"

BASE="$ROOT/out/bench"
DATA="$BASE/data"
RUN="$BASE/run-$(date +%Y%m%d-%H%M%S)-$$"
mkdir -p "$DATA" "$RUN" || { printf '无法建立 %s\n' "$RUN"; exit 2; }

HISTORY="$BASE/history.tsv"

to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

host() { (cd "$ROOT" && dotnet "$DLL_REL" "$@"); }
field() { printf '%s' "$1" | sed -n "s/.*\"$2\":\(-*[0-9][0-9]*\).*/\1/p"; }

# 为什么用 Release：Debug 的 JIT 不做内联/不做边界消除，SHA-256、memcpy、CRC 查表全部按
# 未优化代码跑，CPU 时间是 Release 的数倍 —— 拿它当基线会把"编译选项"当成"代码效率"。
# 门禁脚本仍然跑 Debug（它们只判行为不判速度），这里的 DLL 路径与它们不同是**刻意的**。
printf '== bench-transfer ==  标签 %s｜%s MiB × %s 轮（Release）\n' "$LABEL" "$MIB" "$RUNS"

# ── 0. 素材：一个 MIB 大小的伪随机文件（内容无所谓，但要非零，免得碰上文件系统的零块捷径）──
SRC="$DATA/src-$MIB"
BIG="$SRC/big.bin"
if [ ! -f "$BIG" ] || [ "$(wc -c < "$BIG")" -ne "$BYTES_EXPECT" ]; then
  printf '  生成素材 %s MiB → %s\n' "$MIB" "$BIG"
  mkdir -p "$SRC"
  head -c "$BYTES_EXPECT" /dev/urandom > "$BIG" || { printf '素材生成失败\n'; exit 2; }
fi
printf 'warm\n' > "$SRC/warm.txt"
# 期望字节数按素材实算，不写死：写死就会在"多塞一个小文件"时把成功判成失败。
SRC_BYTES=$(( $(wc -c < "$BIG") + $(wc -c < "$SRC/warm.txt") ))

WIN_SRC="$(to_win "$SRC")"
WIN_DB_A="$(to_win "$RUN/a/index.db")"
WIN_CFG_A="$(to_win "$RUN/a/fsync.json")"
mkdir -p "$RUN/a"

# 源库只建一次：`--scan` 要为一整个 GiB 算 CDC 分块 + SHA-256，那是 B3 的量，
# 与本批要看的"传一块要多久"是两件事，混进来就分不清了。
scan_start=$(date +%s%3N)
scan="$(host --scan "$WIN_SRC" --db "$WIN_DB_A" --config "$WIN_CFG_A" --folder tree --json 2>&1)"
scan_code=$?
scan_ms=$(( $(date +%s%3N) - scan_start ))
if [ "$scan_code" -ne 0 ]; then
  printf '  源目录扫描失败：%s\n' "$scan"
  exit 2
fi
printf '  源库：%s 个文件落库，索引耗时 %s ms（不计入吞吐）\n' "$(field "$scan" files)" "$scan_ms"

printf '  预热页缓存…\n'
cat "$BIG" > /dev/null 2>&1 || true

# ── 1. 每轮：新目标目录 + 新库（否则第二轮 0 块，什么都没测到）──
run_one() {
  local n="$1"
  local d="$RUN/r$n"
  mkdir -p "$d/dst" "$d/b" "$d/a"
  local win_dst win_db_b win_cfg_b idfile
  win_dst="$(to_win "$d/dst")"
  win_db_b="$(to_win "$d/b/index.db")"
  win_cfg_b="$(to_win "$d/b/fsync.json")"
  idfile="$d/a/peer.id"

  dotnet "$DLL_REL" --serve --folder tree --db "$WIN_DB_A" --config "$WIN_CFG_A" \
    --port 0 --id-file "$(to_win "$idfile")" --once --allow-unpaired > "$d/serve.log" 2>&1 &
  local serve_pid=$!

  local i
  for i in $(seq 1 600); do
    if [ -s "$idfile" ] && grep -q 'endpoint:' "$d/serve.log"; then
      break
    fi
    sleep 0.1
  done

  local peer port
  peer="$(cat "$idfile" 2>/dev/null)"
  port="$(sed -n 's/.*endpoint: .*:\([0-9]*\).*/\1/p' "$d/serve.log" | head -1)"
  if [ -z "$peer" ] || [ -z "$port" ]; then
    printf '  第 %s 轮：--serve 未就绪\n' "$n"
    printf '    %s\n' "$(tail -3 "$d/serve.log" 2>/dev/null | tr '\n' ' ')"
    kill "$serve_pid" 2>/dev/null
    return 1
  fi

  local pull_start pull_code pull wall
  pull_start=$(date +%s%3N)
  pull="$(host --pull 127.0.0.1 --port "$port" --peer-id "$peer" \
    --into "$win_dst" --db "$win_db_b" --config "$win_cfg_b" --folder tree --json 2>&1)"
  pull_code=$?
  wall=$(( $(date +%s%3N) - pull_start ))

  wait "$serve_pid" 2>/dev/null
  local serve_code=$?

  # 逐字节核对：吞吐再高，内容不对也是假的。
  local identical=0
  if cmp -s "$BIG" "$d/dst/big.bin"; then identical=1; fi

  local blocks bytes tms ccpu sms scpu alloc gen2 flush
  blocks="$(field "$pull" blocks)"
  bytes="$(field "$pull" bytes)"
  tms="$(field "$pull" transferMs)"
  ccpu="$(field "$pull" cpuMs)"
  alloc="$(field "$pull" allocMb)"
  gen2="$(field "$pull" gen2)"
  flush="$(field "$pull" flushMs)"
  sms="$(sed -n 's/.*耗时 \([0-9]*\) ms，CPU \([0-9]*\) ms.*/\1/p' "$d/serve.log" | tail -1)"
  scpu="$(sed -n 's/.*耗时 \([0-9]*\) ms，CPU \([0-9]*\) ms.*/\2/p' "$d/serve.log" | tail -1)"

  printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' \
    "$1" "$pull_code" "$blocks" "$bytes" "$tms" "$ccpu" "$sms" "$scpu" "$wall" "$identical" "$scan_ms" \
    "$(field "$pull" failed)" "$alloc" "$gen2" "$flush" >> "$d/row.tsv"

  if [ "$pull_code" -ne 0 ] || [ "$identical" -ne 1 ] || [ "$bytes" != "$SRC_BYTES" ]; then
    printf '  第 %s 轮失败：exit=%s bytes=%s/%s 一致=%s\n' "$n" "$pull_code" "$bytes" "$SRC_BYTES" "$identical"
    printf '    %s\n' "$(printf '%s' "$pull" | head -c 300)"
    printf '    %s\n' "$(tail -3 "$d/serve.log" 2>/dev/null | tr '\n' ' ')"
    return 1
  fi

  printf '  第 %s 轮：%s 块 / %s B｜传输 %s ms（其中落盘 %s，CPU %s，分配 %s MB）｜服务端 %s ms（CPU %s ms）｜墙钟 %s ms\n' \
    "$n" "$blocks" "$bytes" "$tms" "$flush" "$ccpu" "$alloc" "$sms" "$scpu" "$wall"

  # 目标文件 1 GiB × 轮数，留着没意义（下一轮会新建目录）。
  rm -f "$d/dst/big.bin"
}

FAILED_RUNS=0
n=1
while [ "$n" -le "$RUNS" ]; do
  run_one "$n" || FAILED_RUNS=$((FAILED_RUNS + 1))
  n=$((n + 1))
done

ROWS="$RUN/rows.tsv"
: > "$ROWS"
for f in "$RUN"/r*/row.tsv; do
  [ -f "$f" ] && cat "$f" >> "$ROWS"
done

if [ ! -s "$ROWS" ]; then
  printf '没有任何一轮成功，无法给出基准\n'
  exit 1
fi

# ── 2. 取中位数：单轮会被一次 GC 或一次杀毒扫描带偏，中位数是"这台机器上典型的一轮"──
median_of() {
  awk -F'\t' -v col="$2" '{ print $col }' "$1" | sort -n | awk '{ a[NR] = $1 } END { if (NR == 0) { print "" } else { print a[int((NR + 1) / 2)] } }'
}

m_blocks="$(median_of "$ROWS" 3)"
m_bytes="$(median_of "$ROWS" 4)"
m_tms="$(median_of "$ROWS" 5)"
m_ccpu="$(median_of "$ROWS" 6)"
m_sms="$(median_of "$ROWS" 7)"
m_scpu="$(median_of "$ROWS" 8)"
m_wall="$(median_of "$ROWS" 9)"
m_scan="$(median_of "$ROWS" 11)"
m_alloc="$(median_of "$ROWS" 13)"
m_gen2="$(median_of "$ROWS" 14)"
m_flush="$(median_of "$ROWS" 15)"

mib_per_s() {
  # bytes / ms → MiB/s，整数运算，避免 bc 依赖
  local b="$1" ms="$2"
  if [ -z "$b" ] || [ -z "$ms" ] || [ "$ms" -le 0 ]; then printf '0'; return; fi
  printf '%d' $(( b / 1024 / 1024 * 1000 / ms ))
}

m_through="$(mib_per_s "$m_bytes" "$m_tms")"
net_ms=$(( m_tms - m_flush ))
[ "$net_ms" -lt 1 ] && net_ms=1
m_net_through="$(mib_per_s "$m_bytes" "$net_ms")"
s_through="$(mib_per_s "$m_bytes" "$m_sms")"

printf '\n  中位数（%s 轮成功 %s 轮）\n' "$RUNS" "$(( RUNS - FAILED_RUNS ))"
printf '    块数        %s\n' "$m_blocks"
printf '    端到端      客户端 %s ms / CPU %s ms → %s MiB/s（含落盘）\n' "$m_tms" "$m_ccpu" "$m_through"
printf '    落盘        %s ms（FlushFileBuffers）→ 盘速上限 %s MiB/s\n' "$m_flush" "$(mib_per_s "$m_bytes" "$m_flush")"
printf '    净传输      %s ms → %s MiB/s（取块+校验+写页缓存，不含落盘）\n' "$net_ms" "$m_net_through"
printf '    分配        %s MB（Gen2 %s 次）→ 每 GiB %s MB\n' "$m_alloc" "$m_gen2" "$(( m_alloc * 1024 / MIB ))"
printf '    服务端      %s ms / CPU %s ms → %s MiB/s\n' "$m_sms" "$m_scpu" "$s_through"
printf '    --pull 墙钟 %s ms（含握手、索引、需求计算、落库）\n' "$m_wall"
printf '    索引（scan）%s ms（不计入吞吐）\n' "$m_scan"

printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' \
  "$(date +%Y-%m-%dT%H:%M:%S)" "$LABEL" "$MIB" "$m_blocks" "$m_bytes" "$m_tms" "$m_ccpu" "$m_sms" "$m_scpu" "$m_through" "$m_wall" \
  "$m_alloc" "$m_gen2" >> "$HISTORY"

# ── 3. 与指定标签对比（同机、同素材、同样的轮数才有可比性）──
if [ -n "$COMPARE" ]; then
  prev="$(awk -F'\t' -v l="$COMPARE" '$2 == l { line = $0 } END { print line }' "$HISTORY" 2>/dev/null)"
  if [ -z "$prev" ]; then
    printf '\n  找不到历史标签 %s（%s）\n' "$COMPARE" "$HISTORY"
  else
    p_tms="$(printf '%s' "$prev" | awk -F'\t' '{ print $6 }')"
    p_ccpu="$(printf '%s' "$prev" | awk -F'\t' '{ print $7 }')"
    p_sms="$(printf '%s' "$prev" | awk -F'\t' '{ print $8 }')"
    p_scpu="$(printf '%s' "$prev" | awk -F'\t' '{ print $9 }')"
    p_thr="$(printf '%s' "$prev" | awk -F'\t' '{ print $10 }')"
    delta() {
      local old="$1" new="$2"
      if [ -z "$old" ] || [ "$old" -le 0 ]; then printf 'n/a'; return; fi
      # 正数 = 变快（新值更小），负数 = 变慢
      printf '%+d%%' $(( (old - new) * 100 / old ))
    }
    # 吞吐是"越大越好"，符号必须反过来。用同一个 delta 会把 84→94 MiB/s 显示成 -11%，
    # 而这张表是给人看"改得对不对"的，符号错一次就足够让下一批做出相反判断。
    delta_up() {
      local old="$1" new="$2"
      if [ -z "$old" ] || [ "$old" -le 0 ]; then printf 'n/a'; return; fi
      printf '%+d%%' $(( (new - old) * 100 / old ))
    }
    printf '\n  对比 %s（正数=变快）\n' "$COMPARE"
    printf '    %-12s %8s %8s %8s\n' metric "$COMPARE" "$LABEL" delta
    printf '    %-12s %8s %8s %8s\n' "transfer-ms" "$p_tms" "$m_tms" "$(delta "$p_tms" "$m_tms")"
    printf '    %-12s %8s %8s %8s\n' "client-cpu" "$p_ccpu" "$m_ccpu" "$(delta "$p_ccpu" "$m_ccpu")"
    printf '    %-12s %8s %8s %8s\n' "server-ms" "$p_sms" "$m_sms" "$(delta "$p_sms" "$m_sms")"
    printf '    %-12s %8s %8s %8s\n' "server-cpu" "$p_scpu" "$m_scpu" "$(delta "$p_scpu" "$m_scpu")"
    printf '    %-12s %8s %8s %8s\n' "MiB/s" "$p_thr" "$m_through" "$(delta_up "$p_thr" "$m_through")"
    p_alloc="$(printf '%s' "$prev" | awk -F'\t' '{ print $12 }')"
    printf '    %-12s %8s %8s %8s\n' "alloc-MB" "$p_alloc" "$m_alloc" "$(delta "$p_alloc" "$m_alloc")"
  fi
fi

printf '\n  历史：%s（标签 %s）\n' "$HISTORY" "$LABEL"
if [ "$FAILED_RUNS" -ne 0 ]; then
  printf '  RESULT=FAIL（%s 轮失败）\n' "$FAILED_RUNS"
  exit 1
fi
printf '  RESULT=PASS\n'
