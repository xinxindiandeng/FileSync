#!/usr/bin/env bash
# check-index.sh —— 端到端断言"磁盘 → 索引库"这条通路（ENGN-M09 / STOR-M01-F4 / STOR-M10）。
#
# 它测的是**行为**，不是语法：
#   1. 首扫必须新增"文件数 + 目录数"条；
#   2. 进程重启后重扫必须 0 新增、全部 Unchanged（id 复用与快速跳过都生效）；
#   3. 改一个文件必须只更新 1 条；改名必须判为"移动"而不是"删除 + 新增"；
#   4. 库文件必须真的落盘（DemoData 时代这条根本没得测）。
#
# 负向对照（已做，见 docs/门禁说明.md）：
#   EXPECT_ADDED_OVERRIDE=5 跑本脚本 → 第 2 项 FAIL（证明断言真在比较，而不是恒真）。
#
# 不覆盖：并发扫描（单写连接下不存在）、权限拒绝目录（需要造 ACL，见 SCAN 自检）、
#         块哈希与 journal（ENGN-M04 未实现）。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-index ==\n'

# 产物路径用**相对路径**：MSYS_NO_PATHCONV=1 下 POSIX 绝对路径会被 dotnet 当成开关
# （报 "dotnet-/g/..."），run-all 里踩过同一个坑。
DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

# 每次跑用全新的唯一目录：不删除任何东西，也就不会撞上"批量删除"护栏。
WORK="$ROOT/out/gate-index/run-$(date +%Y%m%d-%H%M%S)-$$"
TREE="$WORK/tree"
mkdir -p "$TREE/sub" "$TREE/empty" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

# ⚠ 必须把 POSIX 路径转成 Windows 路径再交给 dotnet：
# run-all 会设 MSYS_NO_PATHCONV=1（否则 cl.exe 的 /nologo 会被改写），
# 于是 `/g/repo/out/...` 会原样传给 daemon，Directory.Exists 直接返回 false。
# 转换用 bash 参数展开，不用 sed —— 两份不同的转义写法迟早漂移（见工作区记忆）。
to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

WIN_TREE="$(to_win "$TREE")"
WIN_DB="$(to_win "$WORK/index.db")"

printf 'alpha' > "$TREE/a.txt"
printf 'beta-beta' > "$TREE/b.txt"
printf 'nested' > "$TREE/sub/c.txt"

DB="$WORK/index.db"
scan() { (cd "$ROOT" && dotnet "$DLL_REL" --scan "$WIN_TREE" --db "$WIN_DB" --json 2>/dev/null); }

# 字段提取：JSON 是单行、键唯一。注意不能按子串匹配 —— "indexFiles" 里含 "Files"，
# 所以模式里必须带上键两侧的引号。
field() {
  printf '%s' "$1" | sed -n "s/.*\"$2\":\(-*[0-9][0-9]*\).*/\1/p"
}

first="$(scan)"
if [ -z "$first" ]; then
  bad "首扫产出 JSON" "命令没有输出"
  MIN_CHECKS=1
  summary
fi

files="$(field "$first" files)"
dirs="$(field "$first" directories)"
root1="$(field "$first" root)"
expected=$((files + dirs))

if [ "$(field "$first" added)" = "$expected" ]; then
  ok "首扫新增 = 文件 $files + 目录 $dirs"
else
  bad "首扫新增应等于 $expected" "实得 $(field "$first" added)｜$first"
fi

if [ "$(field "$first" unchanged)" = "0" ] && [ "$(field "$first" updated)" = "0" ]; then
  ok "首扫没有任何 Unchanged/Updated"
else
  bad "首扫不该出现未变或更新" "$first"
fi

if [ -s "$DB" ]; then
  ok "索引库已落盘（$(wc -c < "$DB" | tr -d ' ') 字节）"
else
  bad "索引库文件为空" "$DB"
fi

# ---- 重扫：进程已退出、库还在 ----
second="$(scan)"
override="${EXPECT_ADDED_OVERRIDE:-0}"

if [ "$(field "$second" added)" = "$override" ]; then
  ok "重扫新增 = $override（id 复用生效）"
else
  bad "重扫新增应为 $override" "实得 $(field "$second" added)｜$second"
fi

if [ "$(field "$second" unchanged)" = "$expected" ]; then
  ok "重扫 $expected 条全部 Unchanged（快速跳过生效）"
else
  bad "重扫未变数应为 $expected" "实得 $(field "$second" unchanged)｜$second"
fi

if [ "$(field "$second" root)" = "$root1" ] && [ "$root1" != "" ]; then
  ok "根条目 id 跨进程稳定（$root1）"
else
  bad "根条目 id 不稳定" "首扫 $root1 → 重扫 $(field "$second" root)"
fi

# ---- 改一个文件 ----
printf 'alpha-changed' > "$TREE/a.txt"
third="$(scan)"
if [ "$(field "$third" updated)" = "1" ] && [ "$(field "$third" added)" = "0" ]; then
  ok "改 1 个文件 → 更新 1、新增 0"
else
  bad "改 1 个文件应只更新 1 条" "$third"
fi

# ---- 改名：FileId 命中应判为移动 ----
mv "$TREE/b.txt" "$TREE/b-renamed.txt"
fourth="$(scan)"
if [ "$(field "$fourth" moved)" = "1" ] && [ "$(field "$fourth" added)" = "0" ]; then
  ok "改名 → 判为移动、未计为新增"
else
  bad "改名应判为移动 1 条" "$fourth"
fi

MIN_CHECKS=8
summary
