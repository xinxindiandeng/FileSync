#!/usr/bin/env bash
# check-preview.sh —— 分页预览与定位的端到端门禁。
#
# 验的不是"有个分页函数"，而是只能量、算不出来的性质：
#   1. 9 MiB 真实文件逐页读完，**消费的字节数恰好等于文件大小**（拼得回去，不多不少）；
#   2. 每一页单独序列化成信封后仍 < 1 MiB —— 包括"全换行"这个最坏转义情形（1 字节 → \n 两字节）；
#   3. 两页之间文件被改 → 第二页判 FS-4090，而不是把两份内容缝成一份；
#   4. 按行定位的偏移与 awk 独立扫一遍算出的值逐字节一致（双实现对照），
#      且定位后能读到文件末尾、行中间起点会被推到行首、越界行号报实际总行数。
#
# 为什么用 --preview-probe 而不是起 daemon 走管道：探针驱动的是 PreviewReader / PreviewLocator
# 本身（生产代码路径），而"所有页拼回去"这件事必须看到整份文件才判得出来。
# 管道那一层由 IpcServer 的写侧帧守卫覆盖，两条合起来才是完整证据链。
#
# 负向对照（docs/门禁说明.md）：
#   48. 把 PreviewPager 的换行优先分支去掉（只按 UTF-8 边界切）→ 第 2 项仍绿，
#       但把页预算从 480 KiB 改成 512 KiB → 第 2 项立刻红（帧装不下）。这就是"为什么是 480"。
#   49. 把 PreviewPager.AlignToLineStart 改成恒返回 -1 → 只有"行中间起点应对齐"那一项红，
#       其余 11 项仍绿 —— 证明这条断言只盯对齐，不是靠"定位整体能用"顺带绿的。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-preview ==\n'

MIN_CHECKS=12

# run-all 会导 MSYS_NO_PATHCONV=1：POSIX 绝对路径不再自动转成 Windows 路径，
# 直接拼给 dotnet 会变成 "dotnet-/g/..."（既不是 dll 也不是命令）。统一用 to_win。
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

WORK="$ROOT/out/preview"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
mkdir -p "$WORK" 2>/dev/null || true

probe() {
  local file="$1" budget="$2"
  shift 2
  dotnet "$DLL_REL" --preview-probe "$(to_win "$file")" --max-bytes "$budget" "$@" --json 2>&1
}

# ── 夹具 ──
BIG="$WORK/big.log"
awk 'BEGIN { for (i = 0; i < 130000; i++) print "2026-11-27T10:00:00 INFO pipeline tick " i " abcdefghijklmnopqrstuvwxyz" }' > "$BIG"
BIG_BYTES=$(wc -c < "$BIG" | tr -d ' ')

DENSE="$WORK/dense.log"
head -c 8388608 /dev/zero | tr '\0' '\n' > "$DENSE"

ONELINE="$WORK/oneline.txt"
head -c 2097152 /dev/zero | tr '\0' 'a' > "$ONELINE"

CAP="$WORK/cap.log"
head -c 2097152 /dev/zero | tr '\0' 'b' > "$CAP"

# ── 1. 多页拼得回去 ──
big_json="$(probe "$BIG" 16777216)"
big_pages="$(printf '%s' "$big_json" | grep -o '"pages":[0-9]*' | cut -d: -f2)"
if printf '%s' "$big_json" | grep -q '"ok":true' \
   && printf '%s' "$big_json" | grep -q "\"bytes\":$BIG_BYTES" \
   && [ -n "$big_pages" ] && [ "$big_pages" -ge 10 ]; then
  ok "9 MiB 日志逐页读完，字节数与文件一致（页数 ${big_pages}）"
else
  bad "多页拼接应等于文件大小" "$big_json"
fi

# ── 2. 每页装得进一帧（含最坏转义）──
big_frame="$(printf '%s' "$big_json" | grep -o '"maxFrame":[0-9]*' | cut -d: -f2)"
if [ -n "$big_frame" ] && [ "$big_frame" -lt 1048576 ]; then
  ok "普通日志每页序列化后 < 1 MiB（实测 ${big_frame} B）"
else
  bad "普通日志页超过帧上限" "maxFrame=${big_frame:-?}"
fi

dense_json="$(probe "$DENSE" 16777216)"
dense_frame="$(printf '%s' "$dense_json" | grep -o '"maxFrame":[0-9]*' | cut -d: -f2)"
if printf '%s' "$dense_json" | grep -q '"ok":true' \
   && [ -n "$dense_frame" ] && [ "$dense_frame" -lt 1048576 ]; then
  ok "全换行（最坏转义 2×）每页仍 < 1 MiB（实测 ${dense_frame} B）"
else
  bad "最坏转义下页超帧" "$dense_json"
fi

# ── 3. 单行超长：按 UTF-8 边界切，不产生半个字符 ──
one_json="$(probe "$ONELINE" 16777216)"
one_broken="$(printf '%s' "$one_json" | grep -o '"brokenLines":[0-9]*' | cut -d: -f2)"
if printf '%s' "$one_json" | grep -q '"ok":true' && [ "${one_broken:-0}" -gt 0 ]; then
  ok "单行 2 MiB 按字符边界切（严格解码通过，8+ 页标为非行首）"
else
  bad "单行文件应能切且不产生替换字符" "$one_json"
fi

# ── 4. 总量上限：不再越界读，也不丢字节 ──
cap_json="$(probe "$CAP" 65536)"
if printf '%s' "$cap_json" | grep -q '"ok":true' \
   && printf '%s' "$cap_json" | grep -q '"bytes":65536'; then
  ok "总量上限生效（maxBytes=64 KiB 只给 64 KiB）"
else
  bad "总量上限应截在 64 KiB" "$cap_json"
fi

# ── 5. 跨页改动 → FS-4090 ──
MUT="$WORK/mut.txt"
cp "$ONELINE" "$MUT"
mut_json="$(probe "$MUT" 16777216 --mutate)"
if printf '%s' "$mut_json" | grep -q '"stale":true' && printf '%s' "$mut_json" | grep -q '"ok":true'; then
  ok "两页之间改文件 → 判内容已变（不缝两份内容）"
else
  bad "跨页改动应判 FS-4090" "$mut_json"
fi

# ── 6. 负向对照：不存在的文件必须失败（探针会红，不是永远绿）──
missing_out="$(dotnet "$DLL_REL" --preview-probe "$(to_win "$WORK/no-such-file")" --json 2>&1)"
missing_code=$?
if [ "$missing_code" -eq 2 ]; then
  ok "探针自身会红：不存在的文件返回 2"
else
  bad "不存在的文件应返回 2" "exit=$missing_code｜$missing_out"
fi

# ── 7~11. 定位：按行算偏移、起点对齐行首、跳末尾、行号越界 ──
# 期望偏移用 awk 独立扫一遍算出来（期望值必须来自文件本身，不能引实现里的算式）。
line_offset() {
  LC_ALL=C awk -v want="$2" 'BEGIN{o=0;n=1} { if (n==want) { print o; exit } o += length($0)+1; n++ }' "$1"
}
json_num() { printf '%s' "$1" | grep -o "\"$2\":[0-9]*" | cut -d: -f2; }

line1000="$(line_offset "$BIG" 1000)"
line1001="$(line_offset "$BIG" 1001)"
total_lines="$(wc -l < "$BIG" | tr -d ' ')"

seek_json="$(probe "$BIG" 16777216 --line 1000)"
if [ -n "$line1000" ] && [ "$(json_num "$seek_json" offset)" -eq "$line1000" ] \
   && printf '%s' "$seek_json" | grep -q '"seekExact":true'; then
  ok "按行定位：第 1000 行偏移与 awk 独立计算一致（${line1000} B）"
else
  bad "第 1000 行偏移应等于 awk 算出的值" "期望 ${line1000:-?}｜$seek_json"
fi

if printf '%s' "$seek_json" | grep -q '"ok":true' \
   && [ "$(json_num "$seek_json" bytes)" -eq "$((BIG_BYTES - line1000))" ]; then
  ok "按行定位后读到底：字节数 = 文件大小 − 起点（预算不再夹住 offset）"
else
  bad "从第 1000 行读到底应覆盖剩余全部字节" "$seek_json"
fi

mid_json="$(probe "$BIG" 16777216 --at "$((line1000 + 7))")"
if [ "$(json_num "$mid_json" offset)" -eq "$line1001" ] \
   && printf '%s' "$mid_json" | grep -q '"atLineStart":true'; then
  ok "起点落在行中间 → 对齐到下一行行首（${line1001} B）"
else
  bad "行中间起点应被推到下一行行首" "期望 ${line1001:-?}｜$mid_json"
fi

beyond_json="$(probe "$BIG" 16777216 --line 999999)"
if printf '%s' "$beyond_json" | grep -q '"seekExact":false' \
   && [ "$(json_num "$beyond_json" seekLine)" -eq "$total_lines" ]; then
  ok "行号超总行数 → 标注实际总行数（${total_lines} 行），不假装跳到了第 999999 行"
else
  bad "越界行号应报实际总行数" "期望 ${total_lines}｜$beyond_json"
fi

over_out="$(dotnet "$DLL_REL" --preview-probe "$(to_win "$BIG")" --at "$((BIG_BYTES + 1))" --json 2>&1)"
over_code=$?
if [ "$over_code" -eq 1 ]; then
  ok "负向对照：偏移超出文件 → 失败（不返回空页蒙混）"
else
  bad "越界偏移应失败" "exit=$over_code｜$over_out"
fi

summary
